using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using e_Pas_CMS.Data;
using e_Pas_CMS.Models;
using e_Pas_CMS.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace e_Pas_CMS.Controllers;

[Authorize]
public class RegularAuditImportController : Controller
{
    private readonly EpasDbContext _context;
    private readonly ILogger<RegularAuditImportController> _logger;

    // Invoice approval is user-based, never role-based.
    private static readonly string[] FixedInvoiceApprovalUsernames =
    {
        "tri.handayani",
        "rommy.irawan",
        "sabar.kembaren"
    };

    private const string ApprovalFlowPending = "PENDING";

    public RegularAuditImportController(
        EpasDbContext context,
        ILogger<RegularAuditImportController> logger)
    {
        _context = context;
        _logger = logger;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Upload(IFormFile file, string importMode = "REPLACE") =>
        UploadInternal(file, "Regular Audit", "AuditReport", importMode);

    [HttpPost]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> UploadBasicOperational(IFormFile file, string importMode = "REPLACE") =>
        UploadInternal(file, "Basic Operational", "BasicOperationalReport", importMode);

    private async Task<IActionResult> UploadInternal(
        IFormFile file,
        string defaultAuditType,
        string redirectController,
        string importMode)
    {
        var importLabel = defaultAuditType;
        var isBasicOperational =
            defaultAuditType.Equals("Basic Operational", StringComparison.OrdinalIgnoreCase);
        importMode = NormalizeImportMode(importMode);
        var replaceExisting = importMode == "REPLACE";
        if (file == null || file.Length == 0)
        {
            TempData["Error"] = "File CSV belum dipilih.";
            return RedirectToAction("Index", redirectController);
        }

        if (!string.Equals(Path.GetExtension(file.FileName), ".csv", StringComparison.OrdinalIgnoreCase))
        {
            TempData["Error"] = $"Template {importLabel} harus berupa file CSV.";
            return RedirectToAction("Index", redirectController);
        }

        var currentUser = User.Identity?.Name ?? "SYSTEM";
        var nowWithoutTimeZone = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);
        var nowUtc = DateTime.UtcNow;
        // Tracks candidate invoices and their source CSV rows. Used only for
        // actionable diagnostics after an aborted DB transaction is rolled back.
        var invoiceAttempts = new List<InvoiceCreationAttempt>();

        _context.Database.SetCommandTimeout(TimeSpan.FromSeconds(600));

        try
        {
            List<RegularAuditImportRow> rows;

            using (var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, true))
            {
                rows = ReadCsv(reader);
            }

            if (rows.Count == 0)
                throw new InvalidOperationException("CSV tidak memiliki data.");

            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.AuditType))
                    row.AuditType = defaultAuditType;

                // Basic Operational historical CSV may use basic_status / result
                // instead of good_status. Normalize it to the report convention.
                if (isBasicOperational)
                {
                    row.GoodStatus = NormalizeBasicOperationalStatus(
                        FirstNotBlank(row.GoodStatus, row.Result));
                }
            }

            var validRows = rows
                .Where(x => !string.IsNullOrWhiteSpace(x.SpbuNo) && x.AuditDate.HasValue)
                .ToList();

            var skipped = rows.Count - validRows.Count;

            if (validRows.Count == 0)
                throw new InvalidOperationException("Tidak ada row valid. spbu_no dan Audit Date wajib diisi.");

            foreach (var row in validRows)
            {
                if (row.KmRange is < 0m or > 40000m)
                    throw new InvalidOperationException($"Jarak CSV tidak valid pada SPBU {row.SpbuNo}.");
                if (!string.IsNullOrWhiteSpace(row.TrxAuditId) && row.TrxAuditId.Trim().Length > 50)
                {
                    throw new InvalidOperationException(
                        $"trx_audit_id untuk SPBU {row.SpbuNo} melebihi 50 karakter.");
                }
            }

            var duplicateAuditGroups = validRows
                .Where(x => !string.IsNullOrWhiteSpace(x.TrxAuditId))
                .GroupBy(x => x.TrxAuditId.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .ToList();

            if (duplicateAuditGroups.Count > 0)
            {
                var issues = duplicateAuditGroups.SelectMany(g => g.Select(row => new ImportUploadIssue
                {
                    RowNumber = row.CsvRowNumber,
                    SpbuNo = row.SpbuNo,
                    AuditDate = row.AuditDate?.ToString("dd/MM/yyyy") ?? "-",
                    InvoiceNo = "- (belum dibuat)",
                    ExistingStatus = "CSV DUPLIKAT",
                    Reason = $"ID audit sumber {g.Key} muncul pada baris " +
                        string.Join(", ", g.Select(x => x.CsvRowNumber).OrderBy(x => x)) +
                        ". Gunakan satu record per ID audit sumber."
                })).ToList();
                throw new UploadValidationException(
                    $"Upload dibatalkan: ditemukan {duplicateAuditGroups.Count} kelompok ID audit duplikat pada CSV.",
                    issues);
            }

            var duplicateFallbackGroups = validRows
                .GroupBy(x => $"{x.SpbuNo.Trim().ToUpperInvariant()}|{x.AuditDate!.Value:yyyyMMdd}|{(string.IsNullOrWhiteSpace(x.AuditLevel) ? "-" : x.AuditLevel.Trim().ToUpperInvariant())}")
                .Where(g => g.Count() > 1 && g.Any(x => string.IsNullOrWhiteSpace(x.TrxAuditId)))
                .ToList();
            if (duplicateFallbackGroups.Count > 0)
                throw new UploadValidationException("Upload dibatalkan: ditemukan data audit duplikat/ambigu (SPBU, tanggal, level).",
                    duplicateFallbackGroups.SelectMany(g => g.Select(row => new ImportUploadIssue
                    {
                        RowNumber = row.CsvRowNumber,
                        SpbuNo = row.SpbuNo,
                        AuditDate = row.AuditDate!.Value.ToString("dd/MM/yyyy"),
                        InvoiceNo = "-",
                        ExistingStatus = "CSV DUPLIKAT",
                        Reason = "Baris konflik: " + string.Join(", ", g.Select(x => x.CsvRowNumber)) + ". Isi ID audit unik atau hapus baris duplikat."
                    })));

            // =========================================================
            // PRELOAD MASTER / EXISTING DATA - SERIALIZED IMPORT TRANSACTION
            // =========================================================

            await using var dbTransaction = await _context.Database.BeginTransactionAsync();
            await _context.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '30s';");
            await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('epas:invoice-import:v2'));");

            var spbuNos = validRows
                .Select(x => x.SpbuNo.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Tracked because full CSV is allowed to enrich existing SPBU master fields.
            var existingSpbus = await _context.spbus
                .Where(x => spbuNos.Contains(x.spbu_no))
                .ToListAsync();

            var spbuByNo = existingSpbus
                .GroupBy(x => x.spbu_no, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            var allQuestionnaires = await _context.master_questioners
                .AsNoTracking()
                .Where(x => x.category == "CHECKLIST")
                .OrderByDescending(x => x.version)
                .ToListAsync();

            foreach (var row in validRows)
            {
                row.ResolvedMasterQuestionerChecklistId = ResolveMasterQuestionerChecklistId(row, allQuestionnaires);
            }

            var requiredQuestionnaireIds = validRows
                .Select(x => x.ResolvedMasterQuestionerChecklistId)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var questionMapByQuestionnaire = await LoadQuestionMapAsync(requiredQuestionnaireIds);

            // Resolve auditor/verifier identities by username first, then by exact name.
            var userTokens = validRows
                .SelectMany(x => new[]
                {
                    x.Auditor1Username, x.Auditor2Username, x.VerifierUsername,
                    x.Auditor1Name, x.Auditor2Name, x.VerifierName
                })
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var candidateUsers = userTokens.Count == 0
                ? new List<app_user>()
                : await _context.app_users
                    .AsNoTracking()
                    .Where(x => userTokens.Contains(x.username) || userTokens.Contains(x.name))
                    .ToListAsync();

            var userByUsername = candidateUsers
                .Where(x => !string.IsNullOrWhiteSpace(x.username))
                .GroupBy(x => x.username, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            var userByName = candidateUsers
                .Where(x => !string.IsNullOrWhiteSpace(x.name))
                .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            var minAuditDate = DateTime.SpecifyKind(
                validRows.Min(x => x.AuditDate!.Value.Date),
                DateTimeKind.Unspecified);

            var maxAuditDateExclusive = DateTime.SpecifyKind(
                validRows.Max(x => x.AuditDate!.Value.Date).AddDays(1),
                DateTimeKind.Unspecified);

            var existingSpbuIds = existingSpbus
                .Select(x => x.id)
                .Distinct()
                .ToList();

            var existingAudits = new List<trx_audit>();

            if (existingSpbuIds.Count > 0)
            {
                var auditQuery = _context.trx_audits
                    .Where(x =>
                        existingSpbuIds.Contains(x.spbu_id) &&
                        x.audit_execution_time >= minAuditDate &&
                        x.audit_execution_time < maxAuditDateExclusive);

                auditQuery = isBasicOperational
                    ? auditQuery.Where(x => x.audit_type == "Basic Operational")
                    : auditQuery.Where(x => x.audit_type != "Basic Operational");

                existingAudits = await auditQuery.ToListAsync();
            }

            // Explicit trx_audit_id is the primary key for re-import validation.
            // Also load replacement rows that point back to the same source audit ID.
            var sourceAuditIds = validRows
                .Select(x => NullIfEmpty(x.TrxAuditId))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (sourceAuditIds.Count > 0)
            {
                var bySource = await _context.trx_audits
                    .Where(x =>
                        sourceAuditIds.Contains(x.id) ||
                        (x.source_trx_audit_id != null && sourceAuditIds.Contains(x.source_trx_audit_id)))
                    .ToListAsync();

                foreach (var audit in bySource)
                {
                    if (existingAudits.All(x => !string.Equals(x.id, audit.id, StringComparison.OrdinalIgnoreCase)))
                        existingAudits.Add(audit);
                }
            }

            static string AuditKey(string spbuId, DateTime date, string level) =>
                $"{spbuId}|{date:yyyyMMdd}|{level.Trim().ToUpperInvariant()}";

            var auditByKey = existingAudits
                .Where(x => x.audit_execution_time.HasValue && !IsDeletedAudit(x))
                .GroupBy(x => AuditKey(
                    x.spbu_id,
                    x.audit_execution_time!.Value.Date,
                    string.IsNullOrWhiteSpace(x.audit_level) ? "-" : x.audit_level))
                .ToDictionary(
                    x => x.Key,
                    x => x.OrderByDescending(a => a.updated_date ?? a.created_date).First(),
                    StringComparer.OrdinalIgnoreCase);

            var auditBySourceId = existingAudits
                .SelectMany(a =>
                {
                    var keys = new List<string>();
                    if (!string.IsNullOrWhiteSpace(a.id))
                        keys.Add(a.id.Trim());
                    if (!string.IsNullOrWhiteSpace(a.source_trx_audit_id))
                        keys.Add(a.source_trx_audit_id.Trim());
                    return keys.Select(k => new { Key = k, Audit = a });
                })
                .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => x.Audit)
                          .OrderBy(a => IsDeletedAudit(a) ? 1 : 0)
                          .ThenByDescending(a => a.updated_date ?? a.created_date)
                          .First(),
                    StringComparer.OrdinalIgnoreCase);

            // Decide KEEP / REPLACE before touching SPBU master.
            var kept = 0;
            foreach (var row in validRows)
            {
                var spbuNo = row.SpbuNo.Trim();
                spbuByNo.TryGetValue(spbuNo, out var knownSpbu);

                var normalizedAuditLevel = string.IsNullOrWhiteSpace(row.AuditLevel)
                    ? "-"
                    : row.AuditLevel.Trim();

                trx_audit? existing = null;
                var explicitSourceId = NullIfEmpty(row.TrxAuditId);

                if (!string.IsNullOrWhiteSpace(explicitSourceId) &&
                    auditBySourceId.TryGetValue(explicitSourceId, out var bySource) &&
                    !IsDeletedAudit(bySource))
                {
                    existing = bySource;
                }
                else if (string.IsNullOrWhiteSpace(explicitSourceId) && knownSpbu != null)
                {
                    var fallbackKey = AuditKey(
                        knownSpbu.id,
                        AsUnspecified(row.AuditDate!.Value.Date),
                        normalizedAuditLevel);

                    auditByKey.TryGetValue(fallbackKey, out existing);
                }

                row.ExistingAudit = existing;

                if (existing != null && !replaceExisting)
                {
                    // KEEP must not silently retain a month/day-swapped old audit
                    // (and hence reuse its invoice in the wrong billing period).
                    if (existing.audit_execution_time.HasValue &&
                        existing.audit_execution_time.Value.Date != row.AuditDate!.Value.Date)
                    {
                        throw new UploadValidationException(
                            "Upload dibatalkan: tanggal audit CSV berbeda dengan data lama pada mode KEEP.",
                            new[] { new ImportUploadIssue
                            {
                                RowNumber = row.CsvRowNumber,
                                SpbuNo = spbuNo,
                                AuditDate = row.AuditDate.Value.ToString("dd/MM/yyyy"),
                                InvoiceNo = "- (invoice belum dibuat)",
                                ExistingStatus = existing.status ?? "-",
                                Reason = $"Tanggal tersimpan {existing.audit_execution_time.Value:dd/MM/yyyy} " +
                                    $"(audit {existing.id}) berbeda dari CSV. Mode KEEP tidak mengubah data lama; " +
                                    "periksa relasi invoice sebelum memilih REPLACE."
                            } });
                    }

                    row.SkipImport = true;
                    kept++;
                }
            }

            if (validRows.Where(x => !x.SkipImport && x.ExistingAudit != null)
                .GroupBy(x => x.ExistingAudit!.id).Any(g => g.Count() > 1))
                throw new InvalidOperationException("Lebih dari satu baris CSV merujuk audit lama yang sama.");

            var existingAuditIds = existingAudits
                .Select(x => x.id)
                .Distinct()
                .ToList();

            var existingSummaries = existingAuditIds.Count == 0
                ? new List<trx_audit_import_summary>()
                : await _context.trx_audit_import_summaries
                    .Where(x => existingAuditIds.Contains(x.trx_audit_id))
                    .ToListAsync();

            var summaryByAuditId = existingSummaries
                .GroupBy(x => x.trx_audit_id)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            var invoiceAuditIds = existingAuditIds.Count == 0
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(
                    await _context.TrxInvoiceDetails
                        .AsNoTracking()
                        .Where(x => existingAuditIds.Contains(x.TrxAuditId))
                        .Select(x => x.TrxAuditId)
                        .ToListAsync(),
                    StringComparer.OrdinalIgnoreCase);

            try
            {
                await _context.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '8s';");
                await _context.Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '600s';");

                // =====================================================
                // STAGE 1 - SPBU MASTER
                // =====================================================

                foreach (var row in validRows.Where(x => !x.SkipImport))
                {
                    var spbuNo = row.SpbuNo.Trim();
                    var auditDate = AsUnspecified(row.AuditDate!.Value.Date);

                    if (!spbuByNo.TryGetValue(spbuNo, out var spbu))
                    {
                        spbu = new spbu
                        {
                            id = Guid.NewGuid().ToString(),
                            spbu_no = spbuNo,
                            region = RequiredFallback(row.Region),
                            province_name = RequiredFallback(row.ProvinceName),
                            city_name = RequiredFallback(row.CityName),
                            status = "ACTIVE",
                            created_by = currentUser,
                            created_date = nowWithoutTimeZone,
                            updated_by = currentUser,
                            updated_date = nowWithoutTimeZone,
                            wtms = row.Wtms ?? 0m,
                            qq = row.Qq ?? 0m,
                            wmef = row.Wmef ?? 0m,
                            format_fisik = row.FormatFisik ?? 0m,
                            cpo = row.Cpo ?? 0m
                        };

                        _context.spbus.Add(spbu);
                        spbuByNo[spbuNo] = spbu;
                    }

                    // Only overwrite master text if the full CSV actually supplies a value.
                    SetIfNotBlank(row.Region, v => spbu.region = v);
                    SetIfNotBlank(row.ProvinceName, v => spbu.province_name = v);
                    SetIfNotBlank(row.CityName, v => spbu.city_name = v);
                    SetIfNotBlank(row.Address, v => spbu.address = v);
                    SetIfNotBlank(row.TipeSpbu, v => spbu.owner_type = v);
                    SetIfNotBlank(row.Rayon, v => spbu.sbm = v);
                    SetIfNotBlank(row.Sam, v => spbu.sam = v);
                    SetIfNotBlank(row.OwnerName, v => spbu.owner_name = v);
                    SetIfNotBlank(row.ManagerName, v => spbu.manager_name = v);
                    SetIfNotBlank(row.Mor, v => spbu.mor = v);
                    SetIfNotBlank(row.SalesArea, v => spbu.sales_area = v);
                    SetIfNotBlank(row.PhoneNumber1, v => spbu.phone_number_1 = v);
                    SetIfNotBlank(row.KelasSpbu, v => spbu.level = v);
                    SetIfNotBlank(row.AuditNext, v => spbu.audit_next = v);
                    SetIfNotBlank(row.AuditLevel, v => spbu.audit_current = v);
                    SetIfNotBlank(row.GoodStatus, v => spbu.status_good = v);
                    SetIfNotBlank(row.ExcellentStatus, v => spbu.status_excellent = v);

                    if (row.Year.HasValue) spbu.year = row.Year;
                    if (row.Quarter.HasValue) spbu.quater = row.Quarter;
                    if (row.Wtms.HasValue) spbu.wtms = row.Wtms.Value;
                    if (row.Qq.HasValue) spbu.qq = row.Qq.Value;
                    if (row.Wmef.HasValue) spbu.wmef = row.Wmef.Value;
                    if (row.FormatFisik.HasValue) spbu.format_fisik = row.FormatFisik.Value;
                    if (row.Cpo.HasValue) spbu.cpo = row.Cpo.Value;

                    spbu.audit_current_score = row.TotalScore;
                    spbu.audit_current_time = auditDate;
                    spbu.updated_by = currentUser;
                    spbu.updated_date = nowWithoutTimeZone;
                }

                await SaveStageAsync("SPBU");

                // =====================================================
                // STAGE 2 - AUDIT HEADER + SUMMARY
                // =====================================================

                var replacedAuditIds = validRows.Where(x => !x.SkipImport && x.ExistingAudit != null)
                    .Select(x => x.ExistingAudit!.id).Distinct().ToList();
                var affectedInvoiceIds = await DetachReplacedInvoiceDetailsAsync(replacedAuditIds);

                var created = 0;
                var replaced = 0;
                var auditRows = new List<AuditImportContext>();

                foreach (var row in validRows.Where(x => !x.SkipImport))
                {
                    var spbuNo = row.SpbuNo.Trim();
                    var spbu = spbuByNo[spbuNo];
                    var auditDate = AsUnspecified(row.AuditDate!.Value.Date);
                    // Keep the timestamp from sent_date; .Date previously discarded HH:mm:ss.
                    var sendDate = AsUnspecified(row.SendDate ?? row.AuditDate.Value);
                    var normalizedAuditLevel = string.IsNullOrWhiteSpace(row.AuditLevel)
                        ? "-"
                        : row.AuditLevel.Trim();

                    var auditKey = AuditKey(spbu.id, auditDate, normalizedAuditLevel);
                    var existingAudit = row.ExistingAudit;
                    var explicitSourceId = NullIfEmpty(row.TrxAuditId);

                    string sourceAuditId;

                    if (existingAudit != null && replaceExisting)
                    {
                        // Keep the previous data as history. The old audit is only
                        // logically deleted; its checklist/QQ/summary remain attached
                        // to the old trx_audit.id.
                        existingAudit.status = "DELETED";
                        existingAudit.updated_by = currentUser;
                        existingAudit.updated_date = nowWithoutTimeZone;

                        sourceAuditId =
                            explicitSourceId ??
                            NullIfEmpty(existingAudit.source_trx_audit_id) ??
                            existingAudit.id;

                        replaced++;
                    }
                    else
                    {
                        sourceAuditId = explicitSourceId ?? string.Empty;
                    }

                    // Initial import can preserve the source trx_audit.id.
                    // A replacement always receives a new trx_audit.id.
                    var newAuditId =
                        existingAudit == null &&
                        !string.IsNullOrWhiteSpace(explicitSourceId) &&
                        existingAudits.All(x => !string.Equals(x.id, explicitSourceId, StringComparison.OrdinalIgnoreCase))
                            ? explicitSourceId!
                            : Guid.NewGuid().ToString();

                    var audit = new trx_audit
                    {
                        id = newAuditId,
                        source_trx_audit_id = string.IsNullOrWhiteSpace(sourceAuditId)
                            ? newAuditId
                            : sourceAuditId,
                        spbu_id = spbu.id,
                        audit_level = normalizedAuditLevel,
                        audit_type = string.IsNullOrWhiteSpace(row.AuditType)
                            ? defaultAuditType
                            : row.AuditType.Trim(),
                        status = "VERIFIED",
                        form_type_auditor1 = "FULL",
                        form_status_auditor1 = "COMPLETED",
                        km_range = row.KmRange ?? 0m,
                        created_by = currentUser,
                        created_date = row.AuditCreatedDate.HasValue
                            ? AsUnspecified(row.AuditCreatedDate.Value)
                            : sendDate,
                        updated_by = currentUser,
                        updated_date = nowWithoutTimeZone
                    };

                    _context.trx_audits.Add(audit);
                    auditByKey[auditKey] = audit;
                    auditBySourceId[audit.source_trx_audit_id!] = audit;
                    created++;

                    var auditor1 = ResolveUser(row.Auditor1Username, row.Auditor1Name, userByUsername, userByName);
                    var auditor2 = ResolveUser(row.Auditor2Username, row.Auditor2Name, userByUsername, userByName);
                    var verifier = ResolveUser(row.VerifierUsername, row.VerifierName, userByUsername, userByName);

                    audit.report_prefix = NullIfEmpty(row.ReportPrefix) ?? audit.report_prefix ?? "IMP";
                    audit.report_no = NullIfEmpty(row.ReportNo) ?? audit.report_no ?? GenerateReportNo(row);

                    if (row.HasAuditor1Column)
                        audit.app_user_id = auditor1?.id;

                    if (row.HasAuditor2Column)
                        audit.app_user_id_auditor2 = auditor2?.id;

                    if (!string.IsNullOrWhiteSpace(row.ResolvedMasterQuestionerChecklistId))
                        audit.master_questioner_checklist_id = row.ResolvedMasterQuestionerChecklistId;
                    audit.audit_level = normalizedAuditLevel;
                    audit.audit_type = string.IsNullOrWhiteSpace(row.AuditType)
                        ? defaultAuditType
                        : row.AuditType.Trim();
                    audit.score = row.TotalScore;
                    audit.is_imported = true;
                    audit.audit_schedule_date = row.AuditScheduleDate.HasValue
                        ? DateOnly.FromDateTime(row.AuditScheduleDate.Value)
                        : DateOnly.FromDateTime(auditDate);
                    audit.audit_execution_time = auditDate;
                    if (row.HasAuditMomIntroColumn)
                        audit.audit_mom_intro = NullIfEmpty(row.AuditMomIntro);

                    if (row.HasAuditMomFinalColumn)
                        audit.audit_mom_final = NullIfEmpty(row.AuditMomFinal);

                    audit.status = "VERIFIED";
                    audit.form_type_auditor1 = "FULL";
                    audit.form_status_auditor1 = "COMPLETED";
                    audit.good_status = NullIfEmpty(row.GoodStatus);
                    audit.excellent_status = NullIfEmpty(row.ExcellentStatus);
                    if (row.HasVerifierColumn)
                    {
                        audit.approval_by = verifier?.username
                            ?? NullIfEmpty(row.VerifierUsername)
                            ?? audit.approval_by;
                    }
                    else if (string.IsNullOrWhiteSpace(audit.approval_by))
                    {
                        audit.approval_by = currentUser;
                    }
                    audit.approval_date = row.ApprovalDate.HasValue
                        ? AsUnspecified(row.ApprovalDate.Value)
                        : sendDate;
                    if (row.KmRange is > 0m)
                    {
                        audit.km_range = row.KmRange.Value;
                        audit.invoice_distance_source = "CSV";
                    }
                    else
                    {
                        // A zero from older CSV exports often means not measured.
                        var road = string.IsNullOrWhiteSpace(audit.app_user_id) ? null :
                            await _context.Database.SqlQuery<decimal?>($"SELECT public.epas_invoice_road_km({audit.app_user_id}, {spbu.id}) AS \"Value\"").SingleAsync();
                        var measured = road ?? await InvoiceDistanceAsync(audit.app_user_id, spbu.id);
                        audit.km_range = measured ?? 0m;
                        audit.invoice_distance_source = road.HasValue ? "ROAD_MASTER" : measured.HasValue ? "BOUNDARY_ESTIMATE" : "MISSING";
                    }
                    audit.updated_by = currentUser;
                    audit.updated_date = nowWithoutTimeZone;

                    if (!summaryByAuditId.TryGetValue(audit.id, out var summary))
                    {
                        summary = new trx_audit_import_summary
                        {
                            id = Guid.NewGuid().ToString(),
                            trx_audit_id = audit.id,
                            created_by = currentUser,
                            created_date = nowWithoutTimeZone
                        };

                        _context.trx_audit_import_summaries.Add(summary);
                        summaryByAuditId[audit.id] = summary;
                    }

                    summary.send_date = sendDate;
                    summary.audit_date = auditDate;
                    summary.total_score = row.TotalScore;
                    summary.sss = row.Sss;
                    summary.eqnq = row.Eqnq;
                    summary.rfs = row.Rfs;
                    summary.vfc = row.Vfc;
                    summary.epo = row.Epo;
                    summary.wtms = row.Wtms;
                    summary.qq = row.Qq;
                    summary.wmef = row.Wmef;
                    summary.format_fisik = row.FormatFisik;
                    summary.cpo = row.Cpo;
                    summary.kelas_spbu = NullIfEmpty(row.KelasSpbu);
                    summary.audit_next = NullIfEmpty(row.AuditNext);
                    summary.penalty_good_alerts = NullIfEmpty(row.PenaltyGoodAlerts);
                    summary.penalty_excellent_alerts = NullIfEmpty(row.PenaltyExcellentAlerts);
                    summary.source_file = Path.GetFileName(file.FileName);

                    auditRows.Add(new AuditImportContext
                    {
                        Row = row,
                        Audit = audit,
                        SpbuNo = spbuNo
                    });
                }

                await SaveStageAsync("AUDIT/REPORT");

                // =====================================================
                // STAGE 3 - CHECKLIST + QQ DETAIL (NO MEDIA)
                // =====================================================

                var detailAuditIds = auditRows
                    .Where(x => x.Row.HasChecklistPayload || x.Row.HasQqWideColumns)
                    .Select(x => x.Audit.id)
                    .Distinct()
                    .ToList();

                if (detailAuditIds.Count > 0)
                {
                    var existingChecklist = await _context.trx_audit_checklists
                        .Where(x => detailAuditIds.Contains(x.trx_audit_id))
                        .ToListAsync();

                    var qqAuditIds = auditRows
                        .Where(x => x.Row.HasQqWideColumns)
                        .Select(x => x.Audit.id)
                        .Distinct()
                        .ToList();

                    var existingQq = qqAuditIds.Count == 0
                        ? new List<trx_audit_qq>()
                        : await _context.trx_audit_qqs
                            .Where(x => qqAuditIds.Contains(x.trx_audit_id))
                            .ToListAsync();

                    // Wide checklist columns are authoritative when present.
                    var checklistReplaceIds = auditRows
                        .Where(x => x.Row.HasChecklistPayload)
                        .Select(x => x.Audit.id)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    _context.trx_audit_checklists.RemoveRange(
                        existingChecklist.Where(x => checklistReplaceIds.Contains(x.trx_audit_id)));

                    // Wide QQ columns are authoritative when present. If all QQ cells
                    // are blank, existing QQ rows are intentionally cleared.
                    _context.trx_audit_qqs.RemoveRange(existingQq);

                    await SaveStageAsync("DETAIL-CLEAR");
                }

                var pendingDetailWrites = 0;

                foreach (var ctx in auditRows)
                {
                    var row = ctx.Row;
                    var audit = ctx.Audit;

                    if (row.HasChecklistPayload)
                    {
                        if (string.IsNullOrWhiteSpace(audit.master_questioner_checklist_id))
                        {
                            throw new InvalidOperationException(
                                $"Checklist audit {row.SpbuNo} {row.AuditDate:yyyy-MM-dd} tidak dapat diimport karena master_questioner_checklist_id tidak ditemukan.");
                        }

                        if (!questionMapByQuestionnaire.TryGetValue(
                                audit.master_questioner_checklist_id,
                                out var questionMap))
                        {
                            throw new InvalidOperationException(
                                $"Master checklist {audit.master_questioner_checklist_id} tidak memiliki QUESTION yang dapat dipetakan.");
                        }

                        var checklistPayload = BuildChecklistPayload(row, questionMap);

                        foreach (var item in checklistPayload)
                        {
                            _context.trx_audit_checklists.Add(new trx_audit_checklist
                            {
                                id = Guid.NewGuid().ToString(),
                                trx_audit_id = audit.id,
                                master_questioner_detail_id = item.Question.Id,
                                score_input = NullIfEmpty(item.ScoreInput)?.ToUpperInvariant(),
                                score_af = item.ScoreAf ?? CalculateScoreAf(item.ScoreInput, item.Question.IsRelaksasi),
                                score_x = item.ScoreX,
                                comment = NullIfEmpty(item.Comment),
                                status = "ACTIVE",
                                created_by = currentUser,
                                created_date = nowWithoutTimeZone,
                                updated_by = currentUser,
                                updated_date = nowWithoutTimeZone
                            });

                            pendingDetailWrites++;
                            if (pendingDetailWrites >= 1000)
                            {
                                await SaveStageAsync("CHECKLIST/QQ-BATCH");
                                pendingDetailWrites = 0;
                            }
                        }
                    }

                    if (row.HasQqWideColumns)
                    {
                        var qqItems = ParseQqWide(row);

                        foreach (var qq in qqItems)
                        {
                            // At minimum a QQ row needs a nozzle number because the
                            // existing entity/database requires it.
                            if (string.IsNullOrWhiteSpace(qq.NozzleNumber))
                                continue;

                            _context.trx_audit_qqs.Add(new trx_audit_qq
                            {
                                id = Guid.NewGuid().ToString(),
                                trx_audit_id = audit.id,
                                nozzle_number = qq.NozzleNumber.Trim(),
                                du_make = NullIfEmpty(qq.DuMake),
                                du_serial_no = NullIfEmpty(qq.DuSerialNo),
                                product = NullIfEmpty(qq.Product),
                                mode = NullIfEmpty(qq.Mode),
                                quantity_variation_with_measure = qq.QuantityVariationWithMeasure,
                                quantity_variation_in_percentage = qq.QuantityVariationInPercentage,
                                observed_density = qq.ObservedDensity,
                                observed_temp = qq.ObservedTemp,
                                observed_density_15_degree = qq.ObservedDensity15Degree,
                                reference_density_15_degree = qq.ReferenceDensity15Degree,
                                tank_number = NullIfEmpty(qq.TankNumber),
                                density_variation = qq.DensityVariation,
                                status = "ACTIVE",
                                created_by = currentUser,
                                created_date = nowWithoutTimeZone,
                                updated_by = currentUser,
                                updated_date = nowWithoutTimeZone
                            });

                            pendingDetailWrites++;
                            if (pendingDetailWrites >= 1000)
                            {
                                await SaveStageAsync("CHECKLIST/QQ-BATCH");
                                pendingDetailWrites = 0;
                            }
                        }
                    }
                }

                await SaveStageAsync("CHECKLIST/QQ");

                // =====================================================
                // STAGE 4 - MOBILE INVOICE SEED + FIXED APPROVAL FLOW
                // =====================================================
                // Satu invoice = satu batch upload + satu auditor + satu periode.
                // KEEP tidak membuat duplikat; REPLACE mempertahankan draft terkait.
                // Claim tetap dibuat oleh mobile, bukan saat import CMS.
                //
                // Approval flow sudah dibuat otomatis saat upload:
                //   L1 tri.handayani -> L2 rommy.irawan -> L3 sabar.kembaren
                // sehingga setelah final submit mobile (claim UNDER_REVIEW),
                // invoice langsung siap approval tanpa langkah Finance "Proses".

                var invoicePeriodStartDate = await GetInvoicePeriodStartDateAsync();
                var fixedApprovers = await GetFixedInvoiceApproversAsync();

                // Selain audit NEW/REPLACE, audit KEEP yang belum punya invoice juga
                // ikut diseed. Ini mencegah hasil import lama sukses tetapi tidak
                // pernah muncul sebagai invoice claimable.
                var invoiceSeedItems = auditRows
                    .Select(x => new InvoiceSeedItem(x.Audit, x.SpbuNo, x.Row.CsvRowNumber))
                    .ToList();

                invoiceSeedItems.AddRange(
                    validRows
                        .Where(x => x.SkipImport && x.ExistingAudit != null)
                        .Select(x => new InvoiceSeedItem(x.ExistingAudit!, x.SpbuNo.Trim(), x.CsvRowNumber)));

                var newlySeededAuditIds = invoiceSeedItems.Where(x => !invoiceAuditIds.Contains(x.Audit.id)).Select(x => x.Audit.id).Distinct().ToList();
                await SeedGroupedInvoicesAsync(
                    invoiceSeedItems,
                    invoiceAuditIds,
                    affectedInvoiceIds,
                    fixedApprovers,
                    invoicePeriodStartDate,
                    currentUser,
                    nowUtc,
                    invoiceAttempts);

                await SaveStageAsync("MOBILE-INVOICE");
                var touchedInvoiceIds = await _context.TrxInvoiceDetails.AsNoTracking()
                    .Where(x => newlySeededAuditIds.Contains(x.TrxAuditId) && x.Invoice.Status == "NOT_CLAIMED")
                    .Select(x => x.TrxInvoiceId).Distinct().ToListAsync();
                foreach (var touchedId in affectedInvoiceIds.Concat(touchedInvoiceIds).Distinct())
                    await RecalculateDraftLumpsumAsync(touchedId, currentUser, nowUtc);
                await SaveStageAsync("DRAFT-LUMPSUM");
                // If a corrected auditor/date moves the last detail to another period,
                // remove only the now-empty, never-claimed draft header and pending flow.
                foreach (var oldId in affectedInvoiceIds)
                {
                    if (await _context.TrxInvoiceDetails.AnyAsync(x => x.TrxInvoiceId == oldId)) continue;
                    var old = await _context.TrxInvoices.FirstAsync(x => x.Id == oldId);
                    await LockDraftInvoiceAsync(oldId);
                    _context.TrxInvoiceApprovalFlows.RemoveRange(await _context.TrxInvoiceApprovalFlows
                        .Where(x => x.TrxInvoiceId == oldId).ToListAsync());
                    _context.TrxInvoices.Remove(old);
                }
                await SaveStageAsync("EMPTY-INVOICE");
                await dbTransaction.CommitAsync();
                _logger.LogInformation("Invoice import committed: {Mode}, {Replaced} audits replaced, {User}", importMode, replaced, currentUser);

                var fullRows = auditRows.Count(x => x.Row.HasChecklistPayload || x.Row.HasQqWideColumns);

                TempData["Success"] =
                    $"Upload {importLabel} berhasil. New={created}, Replaced={replaced}, Kept={kept}, FullDetail={fullRows}, SkippedInvalid={skipped}.";

                var existingRows = validRows.Where(x => x.ExistingAudit != null).ToList();
                if (existingRows.Count > 0)
                {
                    TempData["ImportDuplicateWarning"] = $"{existingRows.Count} baris sudah ada di database. " +
                        (replaceExisting ? "Mode REPLACE: data diproses sesuai aturan penggantian." : "Mode KEEP: data lama dipertahankan.");
                }
                return RedirectToAction("Index", redirectController);
            }
            catch
            {
                await dbTransaction.RollbackAsync();
                throw;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{AuditType} CSV import failed for {FileName}", importLabel, file.FileName);

            if (ex is UploadValidationException validation)
            {
                SetUploadIssues(validation.Message, validation.Issues);
            }
            else if (FindPostgresException(ex) is { } pg)
            {
                if (pg.SqlState == PostgresErrorCodes.UniqueViolation &&
                    pg.ConstraintName == "trx_invoice_invoice_no_key")
                {
                    // Query after rollback; the transaction's failed command can no
                    // longer be queried. Do not depend on PostgresException.Detail,
                    // which may be redacted in production for security reasons.
                    var issues = await ResolveInvoiceNumberConflictAsync(invoiceAttempts);
                    SetUploadIssues(
                        "Upload dibatalkan: nomor invoice sudah pernah digunakan. " +
                        "Lihat nomor invoice, baris CSV, SPBU, dan alasan pada popup.", issues);
                }
                else
                {
                    TempData["Error"] = pg.SqlState == PostgresErrorCodes.UniqueViolation
                        ? "Upload dibatalkan karena ada data unik yang sudah tersimpan. " +
                          "Hubungi administrator untuk memeriksa data duplikat."
                        : "Upload gagal karena kendala database. Hubungi administrator dengan log upload terkait.";
                }
            }
            else
            {
                TempData["Error"] = ex is InvalidOperationException
                    ? $"Upload {importLabel} gagal: {GetImportError(ex)}"
                    : "Upload gagal karena kendala sistem. Hubungi administrator dan informasikan waktu upload.";
            }
            return RedirectToAction("Index", redirectController);
        }
    }

    // =============================================================
    // QUESTIONNAIRE / CHECKLIST HELPERS
    // =============================================================

    private static string? ResolveMasterQuestionerChecklistId(
        RegularAuditImportRow row,
        List<master_questioner> questionnaires)
    {
        if (!string.IsNullOrWhiteSpace(row.MasterQuestionerChecklistId))
        {
            var explicitMatch = questionnaires.FirstOrDefault(x =>
                string.Equals(x.id, row.MasterQuestionerChecklistId.Trim(), StringComparison.OrdinalIgnoreCase));

            if (explicitMatch != null)
                return explicitMatch.id;
        }

        var questionnaireType = string.IsNullOrWhiteSpace(row.AuditType) ||
                                row.AuditType.Equals("Regular Audit", StringComparison.OrdinalIgnoreCase)
            ? "Mystery Audit"
            : row.AuditType.Trim();

        if (row.MasterQuestionerVersion.HasValue)
        {
            var versionMatch = questionnaires
                .Where(x =>
                    x.version == row.MasterQuestionerVersion.Value &&
                    x.category == "CHECKLIST" &&
                    x.type.Equals(questionnaireType, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.version)
                .FirstOrDefault();

            if (versionMatch != null)
                return versionMatch.id;
        }

        // Same convention already used by Scheduler for Regular Audit.
        var fallback = questionnaires
            .Where(x =>
                x.category == "CHECKLIST" &&
                x.type.Equals(questionnaireType, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.version)
            .FirstOrDefault();

        if (fallback != null)
            return fallback.id;

        // Last safety fallback if a deployment stores Regular Audit literally.
        return questionnaires
            .Where(x =>
                x.category == "CHECKLIST" &&
                x.type.Equals("Regular Audit", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.version)
            .Select(x => x.id)
            .FirstOrDefault();
    }

    private async Task<Dictionary<string, QuestionMap>> LoadQuestionMapAsync(string[] questionnaireIds)
    {
        var result = new Dictionary<string, QuestionMap>(StringComparer.OrdinalIgnoreCase);

        if (questionnaireIds.Length == 0)
            return result;

        var connectionString = _context.Database.GetConnectionString();
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();

        var rows = (await conn.QueryAsync<QuestionMapItem>(@"
            SELECT
                id AS ""Id"",
                master_questioner_id AS ""MasterQuestionerId"",
                number AS ""Number"",
                COALESCE(is_relaksasi, false) AS ""IsRelaksasi""
            FROM master_questioner_detail
            WHERE master_questioner_id = ANY(@ids)
              AND type = 'QUESTION'
            ORDER BY master_questioner_id, order_no;",
            new { ids = questionnaireIds })).ToList();

        foreach (var group in rows.GroupBy(x => x.MasterQuestionerId, StringComparer.OrdinalIgnoreCase))
        {
            result[group.Key] = new QuestionMap(group.ToList());
        }

        return result;
    }

    private static List<ResolvedChecklistItem> BuildChecklistPayload(
        RegularAuditImportRow row,
        QuestionMap questionMap)
    {
        var result = new List<ResolvedChecklistItem>();

        // Human-friendly wide format:
        //   1.1.1.a            = A/B/C/D/E/F/X
        //   1.1.1.a_comment    = free text comment
        //   1.1.1.a_score_x    = numeric X score when score_input = X
        // Legacy double-underscore suffixes are accepted too.
        foreach (var question in questionMap.Items)
        {
            if (string.IsNullOrWhiteSpace(question.Number))
                continue;

            var number = question.Number.Trim();
            var score = row.GetRaw(number);

            var comment = FirstNotBlank(
                row.GetRaw($"{number}_comment"),
                row.GetRaw($"{number}__comment"));

            var scoreX = ParseDecimal(FirstNotBlank(
                row.GetRaw($"{number}_score_x"),
                row.GetRaw($"{number}__score_x")));

            if (string.IsNullOrWhiteSpace(score) &&
                string.IsNullOrWhiteSpace(comment) &&
                !scoreX.HasValue)
            {
                continue;
            }

            var normalizedScore = string.IsNullOrWhiteSpace(score)
                ? null
                : score.Trim().ToUpperInvariant();

            if (!string.IsNullOrWhiteSpace(normalizedScore) &&
                normalizedScore is not ("A" or "B" or "C" or "D" or "E" or "F" or "X"))
            {
                throw new InvalidOperationException(
                    $"Nilai checklist '{number}' untuk SPBU {row.SpbuNo} tidak valid: '{score}'. Gunakan A/B/C/D/E/F/X atau kosong.");
            }

            result.Add(new ResolvedChecklistItem
            {
                Question = question,
                ScoreInput = normalizedScore,
                ScoreAf = CalculateScoreAf(normalizedScore, question.IsRelaksasi),
                ScoreX = scoreX,
                Comment = comment
            });
        }

        return result;
    }

    private static decimal? CalculateScoreAf(string? scoreInput, bool isRelaksasi)
    {
        var score = scoreInput?.Trim().ToUpperInvariant();

        if (isRelaksasi && score == "F")
            return 1.00m;

        return score switch
        {
            "A" => 1.00m,
            "B" => 0.80m,
            "C" => 0.60m,
            "D" => 0.40m,
            "E" => 0.20m,
            "F" => 0.00m,
            _ => null
        };
    }

    private static List<QqCsvPayloadItem> ParseQqWide(RegularAuditImportRow row)
    {
        var indexes = row.RawValues.Keys
            .Select(header => TryGetQqColumnIndex(header, out var index) ? index : (int?)null)
            .Where(index => index.HasValue)
            .Select(index => index!.Value)
            .Distinct()
            .OrderBy(index => index)
            .ToList();

        var result = new List<QqCsvPayloadItem>();

        foreach (var index in indexes)
        {
            var prefix = $"qq_{index}_";

            var item = new QqCsvPayloadItem
            {
                NozzleNumber = row.GetRaw(prefix + "nozzle_number"),
                DuMake = row.GetRaw(prefix + "du_make"),
                DuSerialNo = row.GetRaw(prefix + "du_serial_no"),
                Product = row.GetRaw(prefix + "product"),
                Mode = row.GetRaw(prefix + "mode"),
                QuantityVariationWithMeasure = ParseDecimal(row.GetRaw(prefix + "quantity_variation_with_measure")),
                QuantityVariationInPercentage = ParseDecimal(row.GetRaw(prefix + "quantity_variation_in_percentage")),
                ObservedDensity = ParseDecimal(row.GetRaw(prefix + "observed_density")),
                ObservedTemp = ParseDecimal(row.GetRaw(prefix + "observed_temp")),
                ObservedDensity15Degree = ParseDecimal(row.GetRaw(prefix + "observed_density_15_degree")),
                ReferenceDensity15Degree = ParseDecimal(row.GetRaw(prefix + "reference_density_15_degree")),
                TankNumber = row.GetRaw(prefix + "tank_number"),
                DensityVariation = ParseDecimal(row.GetRaw(prefix + "density_variation"))
            };

            var hasAnyValue =
                !string.IsNullOrWhiteSpace(item.NozzleNumber) ||
                !string.IsNullOrWhiteSpace(item.DuMake) ||
                !string.IsNullOrWhiteSpace(item.DuSerialNo) ||
                !string.IsNullOrWhiteSpace(item.Product) ||
                !string.IsNullOrWhiteSpace(item.Mode) ||
                item.QuantityVariationWithMeasure.HasValue ||
                item.QuantityVariationInPercentage.HasValue ||
                item.ObservedDensity.HasValue ||
                item.ObservedTemp.HasValue ||
                item.ObservedDensity15Degree.HasValue ||
                item.ReferenceDensity15Degree.HasValue ||
                !string.IsNullOrWhiteSpace(item.TankNumber) ||
                item.DensityVariation.HasValue;

            if (!hasAnyValue)
                continue;

            if (string.IsNullOrWhiteSpace(item.NozzleNumber))
            {
                throw new InvalidOperationException(
                    $"QQ baris {index} untuk SPBU {row.SpbuNo} memiliki data tetapi qq_{index}_nozzle_number kosong.");
            }

            result.Add(item);
        }

        return result;
    }

    private static bool TryGetQqColumnIndex(string? header, out int index)
    {
        index = 0;

        if (string.IsNullOrWhiteSpace(header))
            return false;

        var value = header.Trim();
        if (!value.StartsWith("qq_", StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = value.Substring(3);
        var separator = rest.IndexOf('_');
        if (separator <= 0)
            return false;

        return int.TryParse(rest.Substring(0, separator), out index) && index > 0;
    }

    private static bool LooksLikeChecklistColumn(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return false;

        var value = header.Trim();

        if (value.StartsWith("qq_", StringComparison.OrdinalIgnoreCase))
            return false;

        var suffixes = new[]
        {
            "__comment", "__score_x",
            "_comment", "_score_x"
        };

        foreach (var suffix in suffixes)
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length];
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(value) || !char.IsDigit(value[0]))
            return false;

        return value.All(c => char.IsDigit(c) || char.IsLetter(c) || c == '.');
    }

    private static string? FirstNotBlank(params string?[] values)
    {
        return values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
    }

    private static app_user? ResolveUser(
        string? username,
        string? name,
        Dictionary<string, app_user> byUsername,
        Dictionary<string, app_user> byName)
    {
        if (!string.IsNullOrWhiteSpace(username) && byUsername.TryGetValue(username.Trim(), out var byUser))
            return byUser;

        if (!string.IsNullOrWhiteSpace(name) && byName.TryGetValue(name.Trim(), out var byDisplayName))
            return byDisplayName;

        return null;
    }

    private static string NormalizeImportMode(string? importMode)
    {
        var value = (importMode ?? "REPLACE").Trim().ToUpperInvariant();
        return value == "REPLACE" ? "REPLACE" : "KEEP";
    }

    private static bool IsDeletedAudit(trx_audit audit) =>
        string.Equals(audit.status, "DELETED", StringComparison.OrdinalIgnoreCase);

    // =============================================================
    // SAVE / ERROR HELPERS
    // =============================================================

    private async Task SaveStageAsync(string stage)
    {
        if (!_context.ChangeTracker.HasChanges())
            return;

        try
        {
            await _context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"[{stage}] {GetDeepestMessage(ex)}", ex);
        }
    }

    private static string GetImportError(Exception ex)
    {
        var current = ex;

        while (current != null)
        {
            if (current is InvalidOperationException && current.Message.StartsWith("[", StringComparison.Ordinal))
                return current.Message;

            current = current.InnerException;
        }

        return GetDeepestMessage(ex);
    }

    private static string GetDeepestMessage(Exception ex)
    {
        var current = ex;
        while (current.InnerException != null)
            current = current.InnerException;
        return current.Message;
    }

    private void SetUploadIssues(string message, IEnumerable<ImportUploadIssue> issues)
    {
        var collected = issues.ToList();
        TempData["Error"] = message;
        TempData["ImportIssuesJson"] = JsonSerializer.Serialize(collected.Take(12).ToList());
        TempData["ImportIssueCount"] = collected.Count;
    }

    private static PostgresException? FindPostgresException(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
            if (current is PostgresException pg)
                return pg;
        return null;
    }

    private async Task<List<ImportUploadIssue>> ResolveInvoiceNumberConflictAsync(
        IReadOnlyList<InvoiceCreationAttempt> attempts)
    {
        var numbers = attempts.Select(x => x.InvoiceNo).Distinct(StringComparer.Ordinal).ToArray();
        var existing = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (numbers.Length > 0)
            {
                var matches = await _context.TrxInvoices.AsNoTracking()
                    .Where(x => numbers.Contains(x.InvoiceNo))
                    .Select(x => new { x.InvoiceNo, x.Status })
                    .ToListAsync();
                existing = matches.ToDictionary(x => x.InvoiceNo,
                    x => x.Status ?? "-", StringComparer.Ordinal);
            }
        }
        catch (Exception lookupEx)
        {
            _logger.LogWarning(lookupEx, "Unable to resolve invoice number conflict after rollback");
        }

        var conflicted = attempts.Where(x => existing.ContainsKey(x.InvoiceNo)).ToList();
        if (conflicted.Count == 0)
        {
            // A concurrent insert, a collision removed between rollback and lookup,
            // or an older writer outside our numbering lock may be responsible.
            conflicted = attempts.TakeLast(1).ToList();
        }
        if (conflicted.Count == 0)
        {
            return new List<ImportUploadIssue>
            {
                new()
                {
                    RowNumber = 0,
                    SpbuNo = "-",
                    AuditDate = "-",
                    InvoiceNo = "Belum teridentifikasi",
                    ExistingStatus = "Konflik database",
                    Reason = "Nomor invoice duplikat ditolak PostgreSQL sebelum konteks nomor " +
                             "tercatat. Periksa log backend dan riwayat upload."
                }
            };
        }

        return conflicted.SelectMany(attempt => attempt.Issues.Select(row => new ImportUploadIssue
        {
            RowNumber = row.RowNumber,
            SpbuNo = row.SpbuNo,
            AuditDate = row.AuditDate,
            InvoiceNo = attempt.InvoiceNo,
            ExistingStatus = existing.TryGetValue(attempt.InvoiceNo, out var status) ? status : "Tidak diketahui",
            Reason = existing.ContainsKey(attempt.InvoiceNo)
                ? "Nomor invoice ini sudah ada di database. Sistem harus membuat nomor urut berbeda; " +
                  "tidak ada data CSV yang tersimpan dari upload gagal ini."
                : "PostgreSQL menolak nomor invoice sebagai duplikat, tetapi record pemilik nomor " +
                  "belum dapat ditemukan. Periksa upload bersamaan atau generator nomor invoice."
        })).ToList();
    }

    // =============================================================
    // FINANCE
    // =============================================================

    private async Task<int> GetInvoicePeriodStartDateAsync()
    {
        const int defaultStartDate = 16;

        var parameter = await _context.SysParameter
            .AsNoTracking()
            .Where(x => x.Code == "INVOICE_PERIODE_START_DATE" && x.Status == "ACTIVE")
            .Select(x => x.Value)
            .FirstOrDefaultAsync();

        if (string.IsNullOrWhiteSpace(parameter) ||
            !int.TryParse(parameter, out var startDate) ||
            startDate < 1 ||
            startDate > 28)
        {
            return defaultStartDate;
        }

        return startDate;
    }

    private static (DateTime PeriodStartUtc, DateTime PeriodEndUtc) GetInvoicePeriod(
        DateTime auditDate,
        int periodStartDay)
    {
        var auditDateOnly = auditDate.Date;

        DateTime periodStartUtc;
        if (auditDateOnly.Day >= periodStartDay)
        {
            periodStartUtc = new DateTime(
                auditDateOnly.Year,
                auditDateOnly.Month,
                periodStartDay,
                0, 0, 0,
                DateTimeKind.Utc);
        }
        else
        {
            var previousMonth = auditDateOnly.AddMonths(-1);
            periodStartUtc = new DateTime(
                previousMonth.Year,
                previousMonth.Month,
                periodStartDay,
                0, 0, 0,
                DateTimeKind.Utc);
        }

        var periodEndUtc = periodStartUtc.AddMonths(1).AddDays(-1);
        return (periodStartUtc, periodEndUtc);
    }

    private sealed record InvoiceSeedItem(trx_audit Audit, string SpbuNo, int CsvRowNumber);
    private sealed record FixedApproverInfo(string Id, string Username);

    private async Task<List<FixedApproverInfo>> GetFixedInvoiceApproversAsync()
    {
        var users = await _context.app_users
            .AsNoTracking()
            .Where(x =>
                x.status == "ACTIVE" &&
                FixedInvoiceApprovalUsernames.Contains(x.username))
            .Select(x => new FixedApproverInfo(x.id, x.username))
            .ToListAsync();

        var byUsername = users.ToDictionary(
            x => x.Username,
            StringComparer.OrdinalIgnoreCase);

        var missing = FixedInvoiceApprovalUsernames
            .Where(username => !byUsername.ContainsKey(username))
            .ToList();

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Approval invoice gagal dibuat. User ACTIVE tidak ditemukan: " +
                string.Join(", ", missing));
        }

        return FixedInvoiceApprovalUsernames
            .Select(username => byUsername[username])
            .ToList();
    }

    private Task<decimal?> InvoiceDistanceAsync(string? auditorId, string spbuId) =>
        string.IsNullOrWhiteSpace(auditorId) ? Task.FromResult<decimal?>(null) : _context.Database.SqlQuery<decimal?>($"SELECT public.epas_invoice_boundary_km({auditorId}, {spbuId}) AS \"Value\"").SingleAsync();

    // Lock header before checking its state. Never alter a claim or its historical snapshots.
    private async Task LockDraftInvoiceAsync(string invoiceId)
    {
        var status = await _context.Database.SqlQuery<string>($@"SELECT status AS ""Value"" FROM public.trx_invoice WHERE id = {invoiceId} FOR UPDATE").ToListAsync();
        if (status.Count != 1 || status[0] != "NOT_CLAIMED" ||
            await _context.TrxClaims.AnyAsync(x => x.trx_invoice_id == invoiceId) ||
            await _context.TrxInvoiceApprovals.AnyAsync(x => x.TrxInvoiceId == invoiceId) ||
            await _context.TrxInvoiceApprovalFlows.AnyAsync(x => x.TrxInvoiceId == invoiceId && (x.Status != "PENDING" || x.ActionDate != null)) ||
            await _context.TrxInvoiceDetails.AnyAsync(x => x.TrxInvoiceId == invoiceId && (x.Status != "NOT_CLAIMED" || x.IsDeleted || x.TrxInvoiceApprovalDetails.Any())))
            throw new InvalidOperationException($"Invoice {invoiceId} sudah diklaim/diubah. REPLACE dibatalkan agar riwayat tidak rusak.");
    }

    private async Task<List<string>> DetachReplacedInvoiceDetailsAsync(List<string> auditIds)
    {
        if (auditIds.Count == 0) return new List<string>();
        var lines = await _context.TrxInvoiceDetails.Where(x => auditIds.Contains(x.TrxAuditId)).ToListAsync();
        var invoiceIds = lines.Select(x => x.TrxInvoiceId).Distinct().OrderBy(x => x).ToList();
        foreach (var id in invoiceIds) await LockDraftInvoiceAsync(id);
        _context.TrxInvoiceDetails.RemoveRange(lines);
        await SaveStageAsync("REPLACE-OLD-INVOICE-DETAIL");
        return invoiceIds;
    }

    private async Task RecalculateDraftLumpsumAsync(string invoiceId, string user, DateTime nowUtc)
    {
        var lines = await (from d in _context.TrxInvoiceDetails
                           join a in _context.trx_audits on d.TrxAuditId equals a.id
                           where d.TrxInvoiceId == invoiceId && !d.IsDeleted
                           select new { Detail = d, Date = a.audit_execution_time ?? a.created_date, a.km_range, a.status }).ToListAsync();
        if (lines.Any(x => x.status == "DELETED"))
            throw new InvalidOperationException($"Invoice {invoiceId} masih memiliki audit versi lama. Jalankan rekonsiliasi draft dahulu.");
        foreach (var day in lines.GroupBy(x => x.Date.Date))
        {
            bool taken = false;
            foreach (var line in day.OrderBy(x => x.Detail.TrxAuditId, StringComparer.Ordinal))
            {
                var fee = !taken && line.km_range > 80m ? 400000m : 0m;
                if (fee > 0m) taken = true;
                if (line.Detail.LumpsumFee == fee) continue;
                line.Detail.LumpsumFee = fee;
                line.Detail.UpdatedBy = user;
                line.Detail.UpdatedDate = nowUtc;
            }
        }
    }

    private async Task SeedGroupedInvoicesAsync(
        List<InvoiceSeedItem> seedItems,
        HashSet<string> invoiceAuditIds,
        List<string> affectedInvoiceIds,
        IReadOnlyList<FixedApproverInfo> fixedApprovers,
        int invoicePeriodStartDate,
        string currentUser,
        DateTime nowUtc,
        List<InvoiceCreationAttempt> invoiceAttempts)
    {
        nowUtc = ToUtc(nowUtc);

        var candidates = seedItems
            .Where(x => !invoiceAuditIds.Contains(x.Audit.id))
            .ToList();

        foreach (var item in candidates)
        {
            if (string.IsNullOrWhiteSpace(item.Audit.app_user_id))
            {
                throw new InvalidOperationException(
                    $"Invoice tidak dapat dibuat untuk SPBU {item.SpbuNo}: auditor belum ter-mapping ke app_user.");
            }
        }

        if (candidates.Count == 0)
            return;

        var auditorIds = candidates
            .Select(x => x.Audit.app_user_id!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var auditorUsers = await _context.app_users
            .AsNoTracking()
            .Where(x => auditorIds.Contains(x.id) && x.status == "ACTIVE")
            .Select(x => new { x.id, x.username, x.name, x.auditor_code })
            .ToListAsync();

        var auditorById = auditorUsers.ToDictionary(
            x => x.id,
            StringComparer.OrdinalIgnoreCase);

        var missingAuditorIds = auditorIds
            .Where(id => !auditorById.ContainsKey(id))
            .ToList();

        if (missingAuditorIds.Count > 0)
        {
            throw new InvalidOperationException(
                "Invoice tidak dapat dibuat karena auditor tidak ACTIVE/tidak ditemukan: " +
                string.Join(", ", missingAuditorIds));
        }

        var grouped = candidates
            .Select(x =>
            {
                var auditDate = x.Audit.audit_execution_time ?? x.Audit.created_date;
                var period = GetInvoicePeriod(auditDate, invoicePeriodStartDate);
                return new
                {
                    Seed = x,
                    AuditorId = x.Audit.app_user_id!,
                    AuditDate = auditDate,
                    PeriodStart = period.PeriodStartUtc,
                    PeriodEnd = period.PeriodEndUtc
                };
            })
            .GroupBy(x => new
            {
                x.AuditorId,
                x.PeriodStart,
                x.PeriodEnd
            })
            .OrderBy(x => x.Key.AuditorId)
            .ThenBy(x => x.Key.PeriodStart)
            .ToList();

        foreach (var group in grouped)
        {
            var periodStart = group.Key.PeriodStart;
            var periodEnd = group.Key.PeriodEnd;
            var auditor = auditorById[group.Key.AuditorId];

            // A NEW upload is a new invoice batch, even for the same period.
            // REPLACE reuses only the draft actually touched by the replaced audits.
            // Never merge unrelated drafts or attach to a claim already submitted.
            var replacementDrafts = await _context.TrxInvoices
                .Where(x => affectedInvoiceIds.Contains(x.Id) &&
                    x.AppUserId == group.Key.AuditorId &&
                    x.InvoicePeriodStart >= periodStart && x.InvoicePeriodStart < periodStart.AddDays(1) &&
                    x.InvoicePeriodEnd >= periodEnd && x.InvoicePeriodEnd < periodEnd.AddDays(1) &&
                    x.Status == "NOT_CLAIMED")
                .OrderBy(x => x.CreatedDate).ToListAsync();
            if (replacementDrafts.Count > 1)
                throw new InvalidOperationException($"REPLACE mencakup beberapa invoice draft auditor {auditor.username}; upload per invoice agar tidak tergabung.");
            var invoice = replacementDrafts.SingleOrDefault();
            if (invoice != null)
            {
                await LockDraftInvoiceAsync(invoice.Id);
                await _context.Entry(invoice).ReloadAsync();
            }

            if (invoice == null)
            {
                var firstAuditDate = group.Min(x => x.AuditDate);
                var invoiceId = Guid.NewGuid().ToString();
                // Serialize numbering by the printed employee code + year,
                // NOT the database user ID. Different users may share the same
                // 3-digit code, while invoice_no is globally unique.
                var codeDigits = new string((auditor.auditor_code ?? "").Where(char.IsDigit).ToArray());
                if (codeDigits.Length == 0)
                    throw new InvalidOperationException(
                        $"Auditor {auditor.username} belum memiliki auditor_code numerik untuk nomor invoice.");
                var employeeCode = codeDigits.PadLeft(3, '0');
                employeeCode = employeeCode[^3..];
                var sequenceLockKey = $"invoice:code:{employeeCode}:{periodStart.Year}";
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtext({sequenceLockKey}));");

                var invoicePrefix = $"INV/{employeeCode}-";
                var invoiceSuffix = $"/{periodStart.Year}";
                var existingNumbers = await _context.TrxInvoices.AsNoTracking()
                    .Where(x => x.InvoiceNo.StartsWith(invoicePrefix) &&
                                x.InvoiceNo.EndsWith(invoiceSuffix))
                    .Select(x => x.InvoiceNo)
                    .ToListAsync();
                var pendingNumbers = _context.TrxInvoices.Local
                    .Where(x => x.InvoiceNo.StartsWith(invoicePrefix) &&
                                x.InvoiceNo.EndsWith(invoiceSuffix))
                    .Select(x => x.InvoiceNo);

                // After "INV/123-", the remaining text is "001/MULTI/2026".
                // The separator after the sequence is '/', NOT '-'.
                static int ParseSequence(string invoiceNumber, string prefix)
                {
                    var rest = invoiceNumber[prefix.Length..];
                    var separator = rest.IndexOf('/');
                    if (separator != 3) return 0;
                    return int.TryParse(rest[..separator], out var parsed) &&
                           parsed is >= 1 and <= 999 ? parsed : 0;
                }

                var sequence = existingNumbers.Concat(pendingNumbers)
                    .Select(number => ParseSequence(number, invoicePrefix))
                    .DefaultIfEmpty(0).Max() + 1;
                const string spbuSegment = "SPBU";
                string invoiceNo;
                while (true)
                {
                    if (sequence > 999)
                        throw new InvalidOperationException(
                            $"Nomor invoice untuk kode auditor {employeeCode} sudah mencapai batas 999 pada {periodStart.Year}.");
                    invoiceNo = $"INV/{employeeCode}-{sequence:000}/{spbuSegment}/{periodStart.Year}";
                    var alreadyUsed = _context.TrxInvoices.Local.Any(x => x.InvoiceNo == invoiceNo) ||
                        await _context.TrxInvoices.AsNoTracking().AnyAsync(x => x.InvoiceNo == invoiceNo);
                    if (!alreadyUsed) break;
                    sequence++;
                }

                invoiceAttempts.Add(new InvoiceCreationAttempt(
                    invoiceNo,
                    group.Select(x => new ImportUploadIssue
                    {
                        RowNumber = x.Seed.CsvRowNumber,
                        SpbuNo = x.Seed.SpbuNo,
                        AuditDate = x.AuditDate.ToString("dd/MM/yyyy"),
                        InvoiceNo = invoiceNo
                    }).ToList()));

                invoice = new TrxInvoice
                {
                    Id = invoiceId,
                    AppUserId = group.Key.AuditorId,
                    InvoicePrefix = "INV",
                    InvoiceNo = invoiceNo,
                    InvoicePeriodStart = periodStart,
                    InvoicePeriodEnd = periodEnd,
                    IssuedDate = ToUtc(firstAuditDate),
                    DueDate = ToUtc(firstAuditDate).AddDays(30),
                    Status = "NOT_CLAIMED",
                    CreatedBy = currentUser,
                    CreatedDate = nowUtc,
                    UpdatedBy = currentUser,
                    UpdatedDate = nowUtc
                };

                _context.TrxInvoices.Add(invoice);
            }

            await EnsureFixedApprovalFlowAsync(
                invoice,
                fixedApprovers,
                currentUser,
                nowUtc);

            var daysWithLumpsum = new HashSet<DateOnly>();

            foreach (var dayGroup in group
                         .OrderBy(x => x.AuditDate)
                         .ThenBy(x => x.Seed.SpbuNo)
                         .GroupBy(x => DateOnly.FromDateTime(x.AuditDate)))
            {
                var lumpsumTaken = daysWithLumpsum.Contains(dayGroup.Key);

                foreach (var item in dayGroup)
                {
                    if (invoiceAuditIds.Contains(item.Seed.Audit.id))
                        continue;

                    var lumpsum = 0m;
                    if (!lumpsumTaken && item.Seed.Audit.km_range > 80m)
                    {
                        lumpsum = 400000m;
                        lumpsumTaken = true;
                        daysWithLumpsum.Add(dayGroup.Key);
                    }

                    _context.TrxInvoiceDetails.Add(new TrxInvoiceDetail
                    {
                        Id = Guid.NewGuid().ToString(),
                        TrxInvoiceId = invoice.Id,
                        TrxAuditId = item.Seed.Audit.id,
                        AuditFee = 150000m,
                        LumpsumFee = lumpsum,
                        Status = "NOT_CLAIMED",
                        CreatedBy = currentUser,
                        CreatedDate = nowUtc,
                        UpdatedBy = currentUser,
                        UpdatedDate = nowUtc
                    });

                    invoiceAuditIds.Add(item.Seed.Audit.id);
                }
            }
        }
    }

    private async Task EnsureFixedApprovalFlowAsync(
        TrxInvoice invoice,
        IReadOnlyList<FixedApproverInfo> fixedApprovers,
        string currentUser,
        DateTime nowUtc)
    {
        var existingFlows = await _context.TrxInvoiceApprovalFlows
            .Where(x => x.TrxInvoiceId == invoice.Id)
            .OrderBy(x => x.ApprovalLevel)
            .ToListAsync();

        var flowMatches = existingFlows.Count == fixedApprovers.Count &&
                          existingFlows
                              .Select(x => x.ApproverUserId)
                              .SequenceEqual(
                                  fixedApprovers.Select(x => x.Id),
                                  StringComparer.OrdinalIgnoreCase);

        if (flowMatches)
            return;

        if (invoice.Status != "NOT_CLAIMED")
        {
            throw new InvalidOperationException(
                $"Approval flow invoice {invoice.InvoiceNo} tidak sesuai konfigurasi fixed user dan invoice sudah diproses.");
        }

        if (existingFlows.Count > 0)
            _context.TrxInvoiceApprovalFlows.RemoveRange(existingFlows);

        for (var i = 0; i < fixedApprovers.Count; i++)
        {
            _context.TrxInvoiceApprovalFlows.Add(new TrxInvoiceApprovalFlow
            {
                Id = Guid.NewGuid().ToString(),
                TrxInvoiceId = invoice.Id,
                ApprovalLevel = i + 1,
                ApproverUserId = fixedApprovers[i].Id,
                Status = ApprovalFlowPending,
                CreatedBy = currentUser,
                // Approval-flow timestamps use PostgreSQL timestamp WITHOUT time zone.
                CreatedDate = AsUnspecified(nowUtc),
                UpdatedBy = currentUser,
                UpdatedDate = AsUnspecified(nowUtc)
            });
        }
    }

    // =============================================================
    // CSV PARSER - SUPPORTS QUOTED MULTILINE COMMENTS AND WIDE CHECKLIST/QQ COLUMNS
    // =============================================================

    private static List<RegularAuditImportRow> ReadCsv(TextReader reader)
    {
        // Support CSV exported with either comma (,) or semicolon (;) delimiter.
        // Delimiter is detected from the header row only, so decimal-comma values
        // such as 96,67 in semicolon CSV remain part of the same field.
        var csvText = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(csvText))
            return new List<RegularAuditImportRow>();

        var delimiter = DetectCsvDelimiter(csvText);
        using var csvReader = new StringReader(csvText);
        var records = ReadCsvRecords(csvReader, delimiter);
        if (records.Count == 0)
            return new List<RegularAuditImportRow>();

        var header = records[0]
            .Select(x => (x ?? string.Empty).Trim().TrimStart('\uFEFF'))
            .ToList();

        var result = new List<RegularAuditImportRow>();

        for (var r = 1; r < records.Count; r++)
        {
            var values = records[r];
            if (values.All(string.IsNullOrWhiteSpace))
                continue;

            var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Count; i++)
            {
                var key = header[i];
                if (string.IsNullOrWhiteSpace(key))
                    continue;

                raw[key] = i < values.Count ? values[i] : string.Empty;
            }

            string Get(params string[] names)
            {
                foreach (var name in names)
                {
                    var found = raw.FirstOrDefault(x =>
                        NormalizeHeader(x.Key) == NormalizeHeader(name));

                    if (!string.IsNullOrEmpty(found.Key))
                        return found.Value?.Trim() ?? string.Empty;
                }

                return string.Empty;
            }

            bool Has(params string[] names) => names.Any(name =>
                raw.Keys.Any(k => NormalizeHeader(k) == NormalizeHeader(name)));

            var row = new RegularAuditImportRow
            {
                CsvRowNumber = r + 1,
                RawValues = raw,

                // Support legacy Basic Operational export without requiring
                // the business user to rename columns manually.
                TrxAuditId = Get("trx_audit_id", "audit_id", "IdJadwalAudit_PK"),
                // CSV row number includes the header (r=1 is CSV line 2).
                // Mandatory date values are validated rather than silently being
                // interpreted using an English/US month-first culture.
                SendDate = ParseImportDateTime(Get("send_date", "sent_date"), "sent_date", r + 1),
                AuditDate = ParseImportDateTime(Get("Audit Date", "audit_date", "audit_execution_time"), "audit_date", r + 1),
                AuditScheduleDate = ParseDateTime(Get("audit_schedule_date")),
                AuditCreatedDate = ParseDateTime(Get("audit_created_date", "SortValue")),
                ApprovalDate = ParseDateTime(Get("approval_date")),

                SpbuNo = Get("spbu_no"),
                Region = Get("region"),
                ProvinceName = Get("province_name", "province"),
                Year = ParseInt(Get("year")),
                Address = Get("address"),
                CityName = Get("city_name", "city"),
                TipeSpbu = Get("tipe_spbu", "owner_type"),
                Rayon = Get("rayon", "sbm"),
                Sam = Get("sam"),
                OwnerName = Get("owner_name"),
                ManagerName = Get("manager_name"),
                Quarter = ParseInt(Get("quarter", "quater")),
                Mor = Get("mor"),
                SalesArea = Get("sales_area"),
                PhoneNumber1 = Get("phone_number_1", "phone"),

                AuditType = Get("audit_type"),
                AuditLevel = Get("audit_level"),
                AuditNext = Get("audit_next"),
                GoodStatus = Get("good_status", "result", "basic_status"),
                Result = Get("result", "basic_status"),
                ExcellentStatus = Get("excellent_status"),
                TotalScore = ParseDecimal(Get("Total Score", "total_score")),
                Sss = ParseDecimal(Get("SSS", "3S")),
                Eqnq = ParseDecimal(Get("EQnQ", "QQ")),
                Rfs = ParseDecimal(Get("RFS", "RVE")),
                Vfc = ParseDecimal(Get("VFC")),
                Epo = ParseDecimal(Get("EPO")),
                Wtms = ParseDecimal(Get("WTMS")),
                Qq = ParseDecimal(Get("QQ")),
                Wmef = ParseDecimal(Get("WMEF")),
                FormatFisik = ParseDecimal(Get("FORMAT FISIK", "format_fisik")),
                Cpo = ParseDecimal(Get("CPO")),
                KelasSpbu = Get("kelas_spbu"),
                PenaltyGoodAlerts = Get("penalty_good_alerts", "penalty_alerts", "penalty_basic_alert"),
                PenaltyExcellentAlerts = Get("penalty_excellent_alerts"),

                ReportPrefix = Get("report_prefix"),
                ReportNo = Get("report_no"),
                Auditor1Username = Get("auditor1_username"),
                Auditor1Name = Get("auditor1_name", "auditor"),
                Auditor2Username = Get("auditor2_username"),
                Auditor2Name = Get("auditor2_name"),
                VerifierUsername = Get("verifier_username", "approval_by"),
                VerifierName = Get("verifier_name", "verifikator"),
                AuditMomIntro = Get("audit_mom_intro"),
                AuditMomFinal = Get("audit_mom_final", "berita_acara"),
                KmRange = ParseDecimal(Get("km_range", "Jarak dari batas kota", "Jarak (KM)", "Distance KM")),

                MasterQuestionerChecklistId = Get("master_questioner_checklist_id"),
                MasterQuestionerVersion = ParseInt(Get("master_questioner_version", "questionnaire_version")),

                HasAuditor1Column = Has("auditor1_username", "auditor1_name", "auditor"),
                HasAuditor2Column = Has("auditor2_username", "auditor2_name"),
                HasVerifierColumn = Has("verifier_username", "verifier_name", "verifikator", "approval_by"),
                HasAuditMomIntroColumn = Has("audit_mom_intro"),
                HasAuditMomFinalColumn = Has("audit_mom_final", "berita_acara")
            };

            // Checklist scores are ordinary columns such as 1.1.1.a, exactly
            // like the historical Audit_Summary CSV supplied by the business user.
            row.FixedNormalizedHeaders = BuildFixedHeaderSet();
            row.HasDynamicChecklistColumns = raw.Keys.Any(k =>
                !row.FixedNormalizedHeaders.Contains(NormalizeHeader(k)) &&
                LooksLikeChecklistColumn(k));
            row.HasQqWideColumns = raw.Keys.Any(k => TryGetQqColumnIndex(k, out _));

            result.Add(row);
        }

        return result;
    }

    private static char DetectCsvDelimiter(string csvText)
    {
        var inQuotes = false;
        var commaCount = 0;
        var semicolonCount = 0;

        // Inspect only the first logical CSV record/header. Separators inside
        // quoted header values are ignored.
        for (var i = 0; i < csvText.Length; i++)
        {
            var c = csvText[i];

            if (c == '"')
            {
                if (inQuotes && i + 1 < csvText.Length && csvText[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                inQuotes = !inQuotes;
                continue;
            }

            if (inQuotes)
                continue;

            if (c == ',')
                commaCount++;
            else if (c == ';')
                semicolonCount++;
            else if (c == '\r' || c == '\n')
                break;
        }

        return semicolonCount > commaCount ? ';' : ',';
    }

    private static List<List<string>> ReadCsvRecords(TextReader reader, char delimiter)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        while (true)
        {
            var read = reader.Read();
            if (read < 0)
                break;

            var c = (char)read;

            if (c == '"')
            {
                if (inQuotes && reader.Peek() == '"')
                {
                    reader.Read();
                    field.Append('"');
                }
                else
                {
                    inQuotes = !inQuotes;
                }

                continue;
            }

            if (c == delimiter && !inQuotes)
            {
                record.Add(field.ToString());
                field.Clear();
                continue;
            }

            if ((c == '\r' || c == '\n') && !inQuotes)
            {
                if (c == '\r' && reader.Peek() == '\n')
                    reader.Read();

                record.Add(field.ToString());
                field.Clear();

                if (record.Any(x => !string.IsNullOrWhiteSpace(x)))
                    records.Add(record);

                record = new List<string>();
                continue;
            }

            field.Append(c);
        }

        if (field.Length > 0 || record.Count > 0)
        {
            record.Add(field.ToString());
            if (record.Any(x => !string.IsNullOrWhiteSpace(x)))
                records.Add(record);
        }

        if (inQuotes)
            throw new InvalidOperationException("CSV tidak valid: ada quoted field yang belum ditutup.");

        return records;
    }

    private static HashSet<string> BuildFixedHeaderSet()
    {
        var headers = new[]
        {
            "trx_audit_id","audit_id","IdJadwalAudit_PK","SortValue","status",
            "send_date","sent_date","Audit Date","audit_date","audit_execution_time","audit_schedule_date","audit_created_date","approval_date",
            "spbu_no","region","province_name","province","year","address","city_name","city","tipe_spbu","owner_type","rayon","sbm","sam",
            "owner_name","manager_name","quarter","quater","mor","sales_area","phone_number_1","phone",
            "audit_type","audit_level","audit_next","good_status","result","basic_status","excellent_status","Total Score","total_score",
            "SSS","3S","EQnQ","RFS","RVE","VFC","EPO","WTMS","QQ","WMEF","FORMAT FISIK","format_fisik","CPO","kelas_spbu",
            "penalty_good_alerts","penalty_alerts","penalty_basic_alert","penalty_excellent_alerts","report_prefix","report_no",
            "auditor1_username","auditor1_name","auditor","auditor2_username","auditor2_name","verifier_username","approval_by","verifier_name","verifikator",
            "audit_mom_intro","audit_mom_final","berita_acara","km_range",
            "master_questioner_checklist_id","master_questioner_version","questionnaire_version"
        };

        return headers.Select(NormalizeHeader).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // =============================================================
    // BASIC PARSE / FORMAT HELPERS
    // =============================================================

    private static string? NormalizeBasicOperationalStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var status = value.Trim().ToUpperInvariant();

        if (status is "PASSED BASIC OPERATION" or "PASSED BASIC OPERATIONAL" or "PASSED" or "CERTIFIED")
            return "CERTIFIED";

        if (status is "NOT PASSED" or "NOT CERTIFIED" or "FAILED")
            return "NOT CERTIFIED";

        return value.Trim();
    }

    private static decimal? ParseDecimal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim().Replace(" ", string.Empty);

        // CSV historical can contain 94,11 or 94.11. Treat a single separator
        // as the decimal separator, not as a thousands separator.
        if (text.Contains(',') && !text.Contains('.'))
            text = text.Replace(',', '.');
        else if (text.Contains(',') && text.Contains('.'))
        {
            // Whichever separator appears last is considered decimal separator.
            if (text.LastIndexOf(',') > text.LastIndexOf('.'))
                text = text.Replace(".", string.Empty).Replace(',', '.');
            else
                text = text.Replace(",", string.Empty);
        }

        return decimal.TryParse(
            text,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var number)
                ? number
                : null;
    }

    // Explicit date formats: slash/dash DAY-FIRST is always day/month/year.
    // ISO yyyy-MM-dd stays supported for existing CSV exports (tes_invoice.csv).
    // Never fall back to DateTime.TryParse: InvariantCulture may interpret
    // ambiguous inputs like 7/11/2026 as July 11 instead of November 7.
    private static readonly string[] ImportDateFormats =
    {
        "dd/MM/yyyy", "d/M/yyyy",
        "dd/MM/yyyy HH:mm", "d/M/yyyy H:mm",
        "dd/MM/yyyy HH:mm:ss", "d/M/yyyy H:mm:ss",
        "dd/MM/yyyy HH:mm:ss.FFFFFFF", "d/M/yyyy H:mm:ss.FFFFFFF",
        "dd-MM-yyyy", "d-M-yyyy",
        "dd-MM-yyyy HH:mm", "d-M-yyyy H:mm",
        "dd-MM-yyyy HH:mm:ss", "d-M-yyyy H:mm:ss",
        "yyyy-MM-dd", "yyyy-M-d",
        "yyyy-MM-dd HH:mm", "yyyy-M-d H:mm",
        "yyyy-MM-dd HH:mm:ss", "yyyy-M-d H:mm:ss",
        "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-M-d H:mm:ss.FFFFFFF",
        "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
        "yyyy/MM/dd", "yyyy/M/d",
        "yyyy/MM/dd HH:mm", "yyyy/M/d H:mm",
        "yyyy/MM/dd HH:mm:ss", "yyyy/M/d H:mm:ss"
    };

    private static DateTime? ParseDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return DateTime.TryParseExact(
            value.Trim(),
            ImportDateFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
                ? DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified)
                : null;
    }

    private static DateTime? ParseImportDateTime(string? value, string column, int csvRow)
    {
        var parsed = ParseDateTime(value);
        if (parsed.HasValue || string.IsNullOrWhiteSpace(value))
            return parsed;

        throw new InvalidOperationException(
            $"CSV baris {csvRow}, kolom {column}: tanggal '{value.Trim()}' tidak valid. " +
            "Gunakan format dd/MM/yyyy [HH:mm:ss] (hari/bulan/tahun) " +
            "atau ISO yyyy-MM-dd [HH:mm:ss].");
    }

    private static DateTime AsUnspecified(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Unspecified);

    private static DateTime ToUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    private static int? ParseInt(string? value) =>
        int.TryParse(value, out var number) ? number : null;

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string RequiredFallback(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();

    private static string NormalizeHeader(string? value) =>
        (value ?? string.Empty)
            .Trim()
            .Replace(" ", string.Empty)
            .Replace("_", string.Empty)
            .Replace("-", string.Empty)
            .ToLowerInvariant();

    private static string NormalizeForNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "SPBU";

        return new string(value.Where(char.IsLetterOrDigit).ToArray());
    }

    private static string GenerateReportNo(RegularAuditImportRow row)
    {
        var date = row.AuditDate ?? DateTime.Now;
        return $"IMP-{date:yyyyMMdd}-{NormalizeForNumber(row.SpbuNo)}";
    }

    private static void SetIfNotBlank(string? value, Action<string> setter)
    {
        if (!string.IsNullOrWhiteSpace(value))
            setter(value.Trim());
    }

    // =============================================================
    // PRIVATE TYPES
    // =============================================================

    private sealed record InvoiceCreationAttempt(string InvoiceNo, List<ImportUploadIssue> Issues);

    private sealed class UploadValidationException : Exception
    {
        public IReadOnlyList<ImportUploadIssue> Issues { get; }

        public UploadValidationException(string message, IEnumerable<ImportUploadIssue> issues)
            : base(message) => Issues = issues.ToList();
    }

    private sealed class AuditImportContext
    {
        public RegularAuditImportRow Row { get; set; } = null!;
        public trx_audit Audit { get; set; } = null!;
        public string SpbuNo { get; set; } = string.Empty;
    }

    private sealed class QuestionMap
    {
        public List<QuestionMapItem> Items { get; }
        private readonly Dictionary<string, QuestionMapItem> _byId;
        private readonly Dictionary<string, QuestionMapItem> _byNumber;

        public QuestionMap(List<QuestionMapItem> items)
        {
            Items = items;
            _byId = items
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            _byNumber = items
                .Where(x => !string.IsNullOrWhiteSpace(x.Number))
                .GroupBy(x => x.Number!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
        }

        public QuestionMapItem? Resolve(string? id, string? number)
        {
            if (!string.IsNullOrWhiteSpace(id) && _byId.TryGetValue(id.Trim(), out var byId))
                return byId;

            if (!string.IsNullOrWhiteSpace(number) && _byNumber.TryGetValue(number.Trim(), out var byNumber))
                return byNumber;

            return null;
        }
    }

    private sealed class QuestionMapItem
    {
        public string Id { get; set; } = string.Empty;
        public string MasterQuestionerId { get; set; } = string.Empty;
        public string? Number { get; set; }
        public bool IsRelaksasi { get; set; }
    }

    private sealed class ResolvedChecklistItem
    {
        public QuestionMapItem Question { get; set; } = null!;
        public string? ScoreInput { get; set; }
        public decimal? ScoreAf { get; set; }
        public decimal? ScoreX { get; set; }
        public string? Comment { get; set; }
    }

    private sealed class QqCsvPayloadItem
    {
        public string? NozzleNumber { get; set; }
        public string? DuMake { get; set; }
        public string? DuSerialNo { get; set; }
        public string? Product { get; set; }
        public string? Mode { get; set; }
        public decimal? QuantityVariationWithMeasure { get; set; }
        public decimal? QuantityVariationInPercentage { get; set; }
        public decimal? ObservedDensity { get; set; }
        public decimal? ObservedTemp { get; set; }
        public decimal? ObservedDensity15Degree { get; set; }
        public decimal? ReferenceDensity15Degree { get; set; }
        public string? TankNumber { get; set; }
        public decimal? DensityVariation { get; set; }
    }

    private sealed class RegularAuditImportRow
    {
        public int CsvRowNumber { get; set; }
        public Dictionary<string, string> RawValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FixedNormalizedHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public string TrxAuditId { get; set; } = string.Empty;
        public trx_audit? ExistingAudit { get; set; }
        public bool SkipImport { get; set; }

        public DateTime? SendDate { get; set; }
        public DateTime? AuditDate { get; set; }
        public DateTime? AuditScheduleDate { get; set; }
        public DateTime? AuditCreatedDate { get; set; }
        public DateTime? ApprovalDate { get; set; }

        public string SpbuNo { get; set; } = string.Empty;
        public string Region { get; set; } = string.Empty;
        public string ProvinceName { get; set; } = string.Empty;
        public int? Year { get; set; }
        public string Address { get; set; } = string.Empty;
        public string CityName { get; set; } = string.Empty;
        public string TipeSpbu { get; set; } = string.Empty;
        public string Rayon { get; set; } = string.Empty;
        public string Sam { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public string ManagerName { get; set; } = string.Empty;
        public int? Quarter { get; set; }
        public string Mor { get; set; } = string.Empty;
        public string SalesArea { get; set; } = string.Empty;
        public string PhoneNumber1 { get; set; } = string.Empty;

        public string AuditType { get; set; } = string.Empty;
        public string AuditLevel { get; set; } = string.Empty;
        public string AuditNext { get; set; } = string.Empty;
        public string GoodStatus { get; set; } = string.Empty;
        public string Result { get; set; } = string.Empty;
        public string ExcellentStatus { get; set; } = string.Empty;

        public decimal? TotalScore { get; set; }
        public decimal? Sss { get; set; }
        public decimal? Eqnq { get; set; }
        public decimal? Rfs { get; set; }
        public decimal? Vfc { get; set; }
        public decimal? Epo { get; set; }
        public decimal? Wtms { get; set; }
        public decimal? Qq { get; set; }
        public decimal? Wmef { get; set; }
        public decimal? FormatFisik { get; set; }
        public decimal? Cpo { get; set; }
        public decimal? KmRange { get; set; }

        public string KelasSpbu { get; set; } = string.Empty;
        public string PenaltyGoodAlerts { get; set; } = string.Empty;
        public string PenaltyExcellentAlerts { get; set; } = string.Empty;

        public string ReportPrefix { get; set; } = string.Empty;
        public string ReportNo { get; set; } = string.Empty;
        public string Auditor1Username { get; set; } = string.Empty;
        public string Auditor1Name { get; set; } = string.Empty;
        public string Auditor2Username { get; set; } = string.Empty;
        public string Auditor2Name { get; set; } = string.Empty;
        public string VerifierUsername { get; set; } = string.Empty;
        public string VerifierName { get; set; } = string.Empty;
        public string AuditMomIntro { get; set; } = string.Empty;
        public string AuditMomFinal { get; set; } = string.Empty;

        public string MasterQuestionerChecklistId { get; set; } = string.Empty;
        public int? MasterQuestionerVersion { get; set; }
        public string? ResolvedMasterQuestionerChecklistId { get; set; }

        public bool HasDynamicChecklistColumns { get; set; }
        public bool HasQqWideColumns { get; set; }
        public bool HasAuditor1Column { get; set; }
        public bool HasAuditor2Column { get; set; }
        public bool HasVerifierColumn { get; set; }
        public bool HasAuditMomIntroColumn { get; set; }
        public bool HasAuditMomFinalColumn { get; set; }

        public bool HasChecklistPayload => HasDynamicChecklistColumns;

        public string GetRaw(string header)
        {
            if (RawValues.TryGetValue(header, out var exact))
                return exact?.Trim() ?? string.Empty;

            var normalized = NormalizeHeader(header);
            foreach (var pair in RawValues)
            {
                if (NormalizeHeader(pair.Key) == normalized)
                    return pair.Value?.Trim() ?? string.Empty;
            }

            return string.Empty;
        }
    }
}
