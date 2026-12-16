using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using e_Pas_CMS.Data;
using e_Pas_CMS.Models;
using e_Pas_CMS.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

[Authorize]
public class InvoiceController : Controller
{
    private readonly EpasDbContext _context;
    private const int DefaultPageSize = 10;

    private const string InvoiceNotClaimed = "NOT_CLAIMED";
    private const string InvoiceInProgress = "IN_PROGRESS";
    private const string InvoiceCompleted = "COMPLETED";
    private const string InvoiceRejected = "REJECTED";

    private const string InvoiceDetailNotClaimed = "NOT_CLAIMED";
    private const string InvoiceDetailClaimed = "CLAIMED";

    private const string ClaimInProgressSubmit = "IN_PROGRESS_SUBMIT";
    private const string ClaimUnderReview = "UNDER_REVIEW";
    private const string ClaimPendingApproval = "PENDING_APPROVAL";
    private const string ClaimApproved = "APPROVED";
    private const string ClaimRejected = "REJECTED";
    private const string InvoiceDetailInProgress = "IN_PROGRESS";

    private const string ApprovalFlowPending = "PENDING";
    private const string ApprovalFlowApproved = "APPROVED";
    private const string ApprovalFlowRejected = "REJECTED";
    private const string ApprovalFlowCancelled = "CANCELLED";

    // Approval invoice is strictly user-based, never role-based.
    private static readonly string[] FixedApprovalUsernames =
    {
        "tri.handayani",
        "rommy.irawan",
        "sabar.kembaren"
    };

    public InvoiceController(EpasDbContext context)
    {
        _context = context;
    }

    public async Task<IActionResult> Index(
        int pageNumber = 1,
        int pageSize = DefaultPageSize,
        string searchTerm = "",
        string auditorId = "",
        string periodClaim = "",
        string sortColumn = "InvoiceDate",
        string sortDirection = "desc")
    {
        try
        {
            if (pageNumber < 1) pageNumber = 1;
            if (pageSize < 1) pageSize = DefaultPageSize;

            searchTerm = (searchTerm ?? "").Trim();
            auditorId = (auditorId ?? "").Trim();
            periodClaim = (periodClaim ?? "").Trim();

            var currentUser = User.Identity?.Name ?? "";

            var userRegion = await (
                from aur in _context.app_user_roles
                join au in _context.app_users on aur.app_user_id equals au.id
                where au.username == currentUser
                select aur.region
            )
            .Where(r => r != null && r != "")
            .Distinct()
            .ToListAsync();

            var userSbm = await (
                from aur in _context.app_user_roles
                join au in _context.app_users on aur.app_user_id equals au.id
                where au.username == currentUser
                select aur.sbm
            )
            .Where(s => s != null && s != "")
            .Distinct()
            .ToListAsync();

            var query =
                from inv in _context.TrxInvoices.AsNoTracking()
                join claim in _context.TrxClaims.AsNoTracking()
                    on inv.Id equals claim.trx_invoice_id
                join det in _context.TrxInvoiceDetails.AsNoTracking()
                    on inv.Id equals det.TrxInvoiceId
                join aud in _context.trx_audits.AsNoTracking()
                    on det.TrxAuditId equals aud.id
                join sp in _context.spbus.AsNoTracking()
                    on aud.spbu_id equals sp.id
                join usr in _context.app_users.AsNoTracking()
                    on inv.AppUserId equals usr.id into audUser
                from usr in audUser.DefaultIfEmpty()
                where claim.status != "DELETED" &&
                    claim.id == _context.TrxClaims.Where(newer => newer.trx_invoice_id == inv.Id && newer.status != "DELETED")
                        .OrderByDescending(newer => newer.created_date).ThenByDescending(newer => newer.id)
                        .Select(newer => newer.id).FirstOrDefault() &&
                    ((
                        // Mobile Submit
                        // trx_invoice        = IN_PROGRESS
                        // trx_invoice_detail = IN_PROGRESS
                        // trx_claim          = UNDER_REVIEW
                        (claim.status == ClaimUnderReview || claim.status == ClaimInProgressSubmit)
                        && inv.Status == InvoiceInProgress
                        && det.Status == InvoiceDetailInProgress
                    )
                    ||
                    (
                        // Approval berjalan (setelah Level 1 claim menjadi PENDING_APPROVAL)
                        // trx_invoice        = IN_PROGRESS
                        // trx_invoice_detail = IN_PROGRESS
                        // trx_claim          = PENDING_APPROVAL
                        claim.status == ClaimPendingApproval
                        && inv.Status == InvoiceInProgress
                        && det.Status == InvoiceDetailInProgress
                    )
                    ||
                    (
                        // CMS Setuju
                        // trx_invoice        = COMPLETED
                        // trx_invoice_detail = CLAIMED
                        // trx_claim          = APPROVED
                        claim.status == ClaimApproved
                        && inv.Status == InvoiceCompleted
                        && det.Status == InvoiceDetailClaimed
                    )
                    ||
                    (
                        // CMS Tidak Setuju
                        // trx_invoice        = REJECTED
                        // trx_invoice_detail = NOT_CLAIMED
                        // trx_claim          = REJECTED
                        claim.status == ClaimRejected
                        && inv.Status == InvoiceRejected
                        && det.Status == InvoiceDetailNotClaimed
                    ))
                select new
                {
                    Invoice = inv,
                    Claim = claim,
                    Detail = det,
                    Audit = aud,
                    Spbu = sp,
                    SurveyorName = usr.name != null ? usr.name : "-"
                };

            var isFixedApprover = FixedApprovalUsernames.Any(username =>
                string.Equals(username, currentUser, StringComparison.OrdinalIgnoreCase));

            if (!isFixedApprover && (userRegion.Any() || userSbm.Any()))
            {
                query = query.Where(x =>
                    (x.Spbu.region != null && userRegion.Contains(x.Spbu.region)) ||
                    (x.Spbu.sbm != null && userSbm.Contains(x.Spbu.sbm))
                );
            }

            var auditorOptions = await query
                .Where(x => x.Invoice.AppUserId != null && x.Invoice.AppUserId != "")
                .GroupBy(x => new
                {
                    Id = x.Invoice.AppUserId,
                    Name = x.SurveyorName
                })
                .Select(g => new InvoiceAuditorOptionVM
                {
                    Id = g.Key.Id,
                    Name = string.IsNullOrWhiteSpace(g.Key.Name) ? g.Key.Id : g.Key.Name
                })
                .OrderBy(x => x.Name)
                .ToListAsync();

            if (!string.IsNullOrWhiteSpace(auditorId))
            {
                query = query.Where(x => x.Invoice.AppUserId == auditorId);
            }

            if (!string.IsNullOrWhiteSpace(periodClaim))
            {
                if (DateTime.TryParseExact(
                    periodClaim + "-01",
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var monthDate))
                {
                    // claim_date di PostgreSQL kamu terbaca sebagai timestamptz.
                    // Npgsql wajib menerima parameter DateTime dengan Kind=Utc untuk timestamptz.
                    // Jangan pakai DateTimeKind.Unspecified di filter, karena akan error:
                    // Cannot write DateTime with Kind=Unspecified to PostgreSQL type 'timestamp with time zone'.
                    var monthStart = DateTime.SpecifyKind(monthDate.Date, DateTimeKind.Utc);
                    var monthEnd = monthStart.AddMonths(1);

                    query = query.Where(x =>
                        x.Claim.claim_date >= monthStart &&
                        x.Claim.claim_date < monthEnd
                    );
                }
            }

            if (!string.IsNullOrWhiteSpace(searchTerm))
            {
                var keyword = searchTerm.Trim().ToLower();

                query = query.Where(x =>
                    (x.Invoice.InvoiceNo ?? "").ToLower().Contains(keyword) ||
                    (x.Invoice.AppUserId ?? "").ToLower().Contains(keyword) ||
                    (x.Spbu.spbu_no ?? "").ToLower().Contains(keyword) ||
                    (x.SurveyorName ?? "").ToLower().Contains(keyword)
                );
            }

            var grouped = query
                .GroupBy(x => new
                {
                    x.Invoice.Id,
                    x.Invoice.InvoiceNo,
                    x.Invoice.IssuedDate,
                    x.Invoice.AppUserId,
                    x.Invoice.DueDate,
                    ClaimId = x.Claim.id,
                    ClaimStatus = x.Claim.status,
                    ClaimCreatedDate = x.Claim.created_date,
                    ClaimDate = x.Claim.claim_date,
                    x.SurveyorName
                })
                .Select(g => new InvoiceVM
                {
                    Id = g.Key.Id,
                    InvoiceNo = g.Key.InvoiceNo,
                    InvoiceDate = g.Key.IssuedDate,
                    EmployeeId = g.Key.AppUserId,
                    ExpectedDate = g.Key.DueDate,
                    Status = g.Key.ClaimStatus,
                    ClaimSubmittedDate = g.Key.ClaimCreatedDate,
                    SurveyorName = g.Key.SurveyorName,
                    TotalAmount =
                        (
                            _context.TrxClaimDetails
                                .Where(cd => cd.trx_claim_id == g.Key.ClaimId)
                                .Sum(cd => (decimal?)cd.amount) ?? 0
                        )
                        + (_context.TrxInvoiceDetails.Where(d => d.TrxInvoiceId == g.Key.Id && !d.IsDeleted)
                            .Sum(d => (decimal?)(d.AuditFee + (d.LumpsumFee ?? 0m))) ?? 0m)
                });

            ViewBag.SummaryTotalInvoice = await grouped.CountAsync();
            ViewBag.SummaryTotalExpense = await grouped.SumAsync(x => (decimal?)x.TotalAmount) ?? 0m;
            ViewBag.SummaryApproved = await grouped.CountAsync(x => x.Status == ClaimApproved);
            ViewBag.SummaryPending = await grouped.CountAsync(x => x.Status == ClaimUnderReview || x.Status == ClaimPendingApproval);
            ViewBag.SummaryRejected = await grouped.CountAsync(x => x.Status == ClaimRejected);

            grouped = sortColumn switch
            {
                "InvoiceNo" => sortDirection == "asc"
                    ? grouped.OrderBy(x => x.InvoiceNo)
                    : grouped.OrderByDescending(x => x.InvoiceNo),

                "InvoiceDate" => sortDirection == "asc"
                    ? grouped.OrderBy(x => x.InvoiceDate)
                    : grouped.OrderByDescending(x => x.InvoiceDate),

                "ExpectedDate" => sortDirection == "asc"
                    ? grouped.OrderBy(x => x.ExpectedDate)
                    : grouped.OrderByDescending(x => x.ExpectedDate),

                "TotalAmount" => sortDirection == "asc"
                    ? grouped.OrderBy(x => x.TotalAmount)
                    : grouped.OrderByDescending(x => x.TotalAmount),

                "Status" => sortDirection == "asc"
                    ? grouped.OrderBy(x => x.Status)
                    : grouped.OrderByDescending(x => x.Status),

                _ => grouped.OrderByDescending(x => x.InvoiceDate)
            };

            var totalItems = await grouped.CountAsync();

            var items = await grouped
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            var model = new PaginationModel<InvoiceVM>
            {
                Items = items,
                PageNumber = pageNumber,
                PageSize = pageSize,
                TotalItems = totalItems
            };

            ViewBag.SearchTerm = searchTerm;
            ViewBag.AuditorId = auditorId;
            ViewBag.PeriodClaim = periodClaim;
            ViewBag.SortColumn = sortColumn;
            ViewBag.SortDirection = sortDirection;
            ViewBag.AuditorOptions = auditorOptions;

            return View(model);
        }
        catch (Exception ex)
        {
            TempData["Error"] = "Gagal load invoice: " + ex.Message;

            ViewBag.SearchTerm = searchTerm;
            ViewBag.AuditorId = auditorId;
            ViewBag.PeriodClaim = periodClaim;
            ViewBag.SortColumn = sortColumn;
            ViewBag.SortDirection = sortDirection;
            ViewBag.AuditorOptions = new List<InvoiceAuditorOptionVM>();
            ViewBag.SummaryTotalInvoice = 0;
            ViewBag.SummaryTotalExpense = 0m;
            ViewBag.SummaryApproved = 0;
            ViewBag.SummaryPending = 0;
            ViewBag.SummaryRejected = 0;

            return View(new PaginationModel<InvoiceVM>
            {
                Items = new List<InvoiceVM>(),
                PageNumber = 1,
                PageSize = DefaultPageSize,
                TotalItems = 0
            });
        }
    }

    [HttpGet]
    public async Task<IActionResult> Summary(string period = "")
    {
        if (!await HasFinanceReportingRoleAsync()) return Forbid();
        var result = await BuildMonthlySummaryAsync(period);
        return View(result);
    }

    [HttpGet]
    public async Task<IActionResult> ExportSummary(string period = "")
    {
        if (!await HasFinanceReportingRoleAsync()) return Forbid();
        var result = await BuildMonthlySummaryAsync(period);
        // Use a real Excel workbook: CSV cannot store merged headers, styles or formulas.
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("Sheet1");
        var month = DateTime.ParseExact(result.Period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        ws.Style.Font.FontName = "Aptos Narrow";
        ws.Style.Font.FontSize = 11;
        ws.Cell("A3").Value = "SUMMARY INVOICE ";
        ws.Cell("A3").Style.Font.Bold = true;
        ws.Cell("A3").Style.Font.Italic = true;
        ws.Cell("A3").Style.Font.FontSize = 16;
        ws.Cell("D3").Value = month.ToString("MMMM,yyyy", CultureInfo.InvariantCulture).ToUpperInvariant();
        ws.Cell("D3").Style.Font.Bold = true;
        ws.Cell("D3").Style.Font.Italic = true;
        ws.Cell("D3").Style.Font.FontSize = 12;
        ws.Row(3).Height = 21;

        void Header(string range, string label)
        {
            ws.Range(range).Merge().FirstCell().Value = label;
        }

        Header("A6:A8", "No");
        Header("B6:B8", "INVOICE NO");
        Header("C6:C8", "AUDITOR");
        Header("D6:D8", "HOMEBASE");
        Header("E6:F6", "AUDIT DATE");
        Header("E7:E8", "START");
        Header("F7:F8", "ENDING");
        Header("G6:G8", "FEE AUDIT");
        Header("H6:I6", "LUMPSUM TRANSPORT");
        Header("H7:H8", "LUMPSUM ");
        Header("I7:I8", "TRANSPORT");
        Header("J6:K6", "BPJS");
        Header("J7:J8", "KESEHATAN");
        Header("K7:K8", "KETENAGAKERJAAN");
        Header("L6:L8", "VEHICLE");
        Header("M6:M8", "INTERNET");
        Header("N6:N8", "BAGASI");
        Header("O6:O8", "HOTEL");
        Header("P6:P8", "OTHERS");
        Header("Q6:Q8", "TOTAL");

        var header = ws.Range("A6:Q8");
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#E8E8E8");
        header.Style.Font.FontName = "Tahoma";
        header.Style.Font.FontSize = 10;
        header.Style.Font.Bold = true;
        header.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        header.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        header.Style.Alignment.WrapText = true;
        SetAllBorders(header);

        double[] widths = { 5.57, 37.57, 39.29, 21, 12, 11.71, 14, 14, 13.86,
            12.57, 20.29, 11.57, 11.57, 11.86, 11, 12.14, 16 };
        for (var col = 1; col <= widths.Length; col++)
            ws.Column(col).Width = widths[col - 1];

        const int firstRow = 9;
        const string amountFormat = "#,##0;(#,##0);\"-\"";
        var r = firstRow;
        foreach (var item in result.Items)
        {
            ws.Cell(r, 1).Value = r - firstRow + 1;
            ws.Cell(r, 2).Value = item.InvoiceNo;
            ws.Cell(r, 3).Value = item.AuditorName;
            ws.Cell(r, 4).Value = item.Homebase;
            if (item.AuditStart.HasValue) ws.Cell(r, 5).Value = item.AuditStart.Value.Date;
            if (item.AuditEnd.HasValue) ws.Cell(r, 6).Value = item.AuditEnd.Value.Date;
            ws.Cell(r, 7).Value = item.AuditFee;
            ws.Cell(r, 8).Value = item.Lumpsum;
            ws.Cell(r, 9).Value = item.Transport;
            ws.Cell(r, 10).Value = item.BpjsKesehatan;
            ws.Cell(r, 11).Value = item.BpjsKetenagakerjaan;
            ws.Cell(r, 12).Value = item.Vehicle;
            ws.Cell(r, 13).Value = item.Internet;
            ws.Cell(r, 14).Value = item.Bagasi;
            ws.Cell(r, 15).Value = item.Hotel;
            // Retain the amount of the removed category in Others.
            ws.Cell(r, 16).Value = item.Others + item.FreidDocument;
            ws.Cell(r, 17).FormulaA1 = $"SUM(G{r}:P{r})";
            r++;
        }
        if (r > firstRow)
        {
            SetAllBorders(ws.Range(firstRow, 1, r - 1, 17));
            ws.Range(firstRow, 1, r - 1, 17).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Range(firstRow, 3, r - 1, 3).Style.Font.FontName = "Tahoma";
            ws.Range(firstRow, 4, r - 1, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Range(firstRow, 5, r - 1, 6).Style.NumberFormat.Format = "dd-mmm-yy";
            ws.Range(firstRow, 7, r - 1, 17).Style.NumberFormat.Format = amountFormat;
        }

        // Template leaves one blank row between the details and grand total.
        var totalRow = r + 1;
        ws.Cell(totalRow, 2).Value = "TOTAL";
        ws.Cell(totalRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        for (var col = 7; col <= 17; col++)
        {
            var cell = ws.Cell(totalRow, col);
            var letter = ((char)('A' + col - 1)).ToString();
            if (r > firstRow)
                cell.FormulaA1 = $"SUM({letter}{firstRow}:{letter}{r - 1})";
            else
                cell.Value = 0m;
        }
        var totalRange = ws.Range(totalRow, 1, totalRow, 17);
        totalRange.Style.Font.Bold = true;
        totalRange.Style.Font.FontSize = 12;
        ws.Range(totalRow, 7, totalRow, 17).Style.NumberFormat.Format = amountFormat;
        SetAllBorders(totalRange);

        using var stream = new MemoryStream();
        // Persist calculated values as well as formulas so totals are visible
        // in Excel previews and readers that do not recalculate on open.
        workbook.SaveAs(stream, new SaveOptions
        {
            EvaluateFormulasBeforeSaving = true
        });
        return File(stream.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"SUMMARY INVOICE AUDITOR_{month.ToString("MMMM_yyyy", CultureInfo.InvariantCulture)}.xlsx");
    }

    private async Task<InvoiceMonthlySummaryVM> BuildMonthlySummaryAsync(string period)
    {
        // Finance cut-off 16 previous month - 15 current month.
        var jakarta = TimeZoneInfo.FindSystemTimeZoneById("Asia/Jakarta");
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, jakarta);
        var currentMonth = new DateTime(localNow.Year, localNow.Month, 1);
        if (!DateTime.TryParseExact(period + "-01", "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var periodMonth))
            periodMonth = currentMonth;

        var startDay = periodMonth.AddMonths(-1).AddDays(15);
        var endExclusiveDay = periodMonth.AddDays(15);
        // Claim dates are stored as timestamptz, so Jakarta cut-off is converted to UTC.
        var start = TimeZoneInfo.ConvertTimeToUtc(startDay, jakarta);
        var end = TimeZoneInfo.ConvertTimeToUtc(endExclusiveDay, jakarta);

        var invoices = await (
            from claim in _context.TrxClaims.AsNoTracking()
            join inv in _context.TrxInvoices.AsNoTracking() on claim.trx_invoice_id equals inv.Id
            join user in _context.app_users.AsNoTracking() on inv.AppUserId equals user.id into users
            from user in users.DefaultIfEmpty()
            where claim.status == ClaimApproved && inv.Status == InvoiceCompleted
                && claim.claim_date >= start && claim.claim_date < end
                && claim.id == _context.TrxClaims
                    .Where(c => c.trx_invoice_id == inv.Id && c.status != "DELETED")
                    .OrderByDescending(c => c.created_date).ThenByDescending(c => c.id)
                    .Select(c => c.id).FirstOrDefault()
            select new
            {
                inv.Id,
                inv.InvoiceNo,
                inv.AppUserId,
                ClaimId = claim.id,
                AuditorName = user == null ? "-" : user.name,
                AuditorCode = user == null ? "" : user.auditor_code,
                Homebase = user == null ? "" : user.homebase
            }).ToListAsync();

        var invoiceIds = invoices.Select(x => x.Id).ToList();
        var claimIds = invoices.Select(x => x.ClaimId).ToList();
        // LEFT JOIN: retain recorded fees even if historical audit data is missing.
        var audits = await (
            from det in _context.TrxInvoiceDetails.AsNoTracking()
            join aud in _context.trx_audits.AsNoTracking() on det.TrxAuditId equals aud.id into auditRows
            from aud in auditRows.DefaultIfEmpty()
            where invoiceIds.Contains(det.TrxInvoiceId) && det.Status == InvoiceDetailClaimed && !det.IsDeleted
            select new
            {
                det.TrxInvoiceId,
                det.AuditFee,
                det.LumpsumFee,
                Auditor2Id = aud == null ? null : aud.app_user_id_auditor2,
                ExecutionTime = aud == null ? null : aud.audit_execution_time,
                ExecutionTime2 = aud == null ? null : aud.audit_execution_time_auditor2,
                ScheduleDate = aud == null ? null : aud.audit_schedule_date
            }).ToListAsync();
        var expenses = await _context.TrxClaimDetails.AsNoTracking()
            .Where(x => claimIds.Contains(x.trx_claim_id))
            .Select(x => new { x.trx_claim_id, x.claim_item_type, x.description, x.amount })
            .ToListAsync();
        var auditsByInvoice = audits.ToLookup(x => x.TrxInvoiceId);
        var expensesByClaim = expenses.ToLookup(x => x.trx_claim_id);

        var vm = new InvoiceMonthlySummaryVM
        {
            Period = periodMonth.ToString("yyyy-MM"),
            Start = startDay,
            EndExclusive = endExclusiveDay,
            Items = invoices.Select(inv =>
            {
                var lines = auditsByInvoice[inv.Id];
                var dates = lines.Select(x =>
                {
                    var execution = !string.IsNullOrEmpty(inv.AppUserId) && inv.AppUserId == x.Auditor2Id
                        ? x.ExecutionTime2 ?? x.ExecutionTime : x.ExecutionTime;
                    if (execution.HasValue)
                    {
                        var value = execution.Value;
                        return (DateTime?)(value.Kind == DateTimeKind.Utc
                            ? TimeZoneInfo.ConvertTimeFromUtc(value, jakarta).Date : value.Date);
                    }
                    return x.ScheduleDate?.ToDateTime(TimeOnly.MinValue);
                }).Where(x => x.HasValue).ToList();
                var row = new InvoiceMonthlySummaryLineVM
                {
                    InvoiceId = inv.Id,
                    InvoiceNo = inv.InvoiceNo,
                    AuditorName = inv.AuditorName ?? "-",
                    AuditorCode = inv.AuditorCode ?? "",
                    Homebase = inv.Homebase ?? "",
                    AuditStart = dates.Count == 0 ? null : dates.Min(),
                    AuditEnd = dates.Count == 0 ? null : dates.Max(),
                    AuditFee = lines.Sum(x => x.AuditFee),
                    Lumpsum = lines.Sum(x => x.LumpsumFee ?? 0m)
                };
                foreach (var expense in expensesByClaim[inv.ClaimId])
                {
                    // Exactly one bucket per expense; never count the same amount twice.
                    switch (GetSummaryExpenseCategory(expense.claim_item_type, expense.description))
                    {
                        case "TRANSPORT": row.Transport += expense.amount; break;
                        case "BPJS_KESEHATAN": row.BpjsKesehatan += expense.amount; break;
                        case "BPJS_KETENAGAKERJAAN": row.BpjsKetenagakerjaan += expense.amount; break;
                        case "VEHICLE_MAINTENANCE": row.Vehicle += expense.amount; break;
                        case "INTERNET": row.Internet += expense.amount; break;
                        case "FREID_DOCUMENT": row.FreidDocument += expense.amount; break;
                        case "BAGASI": row.Bagasi += expense.amount; break;
                        case "HOTEL": row.Hotel += expense.amount; break;
                        default: row.Others += expense.amount; break;
                    }
                }
                return row;
            }).OrderBy(x => x.AuditorName).ThenBy(x => x.InvoiceNo).ThenBy(x => x.InvoiceId).ToList()
        };
        return vm;
    }

    // Summary-only mapping. Do not change validation, approval or existing claim categories.
    private static string GetSummaryExpenseCategory(string? itemType, string? description)
    {
        var type = (itemType ?? "").Trim().ToUpperInvariant();
        if (type == "BPJS_KESEHATAN" || type == "BPJS_KETENAGAKERJAAN" ||
            type == "VEHICLE_MAINTENANCE" || type == "INTERNET") return type;

        // Mobile stores extra expenses under OTHER / OTHER-n. Use description only
        // for these generic categories (or when type is missing).
        var generic = string.IsNullOrWhiteSpace(type) || type == "OTHER" || type == "OTHERS" || type.StartsWith("OTHER-");
        var candidate = generic ? description ?? "" : type;
        var value = candidate.ToUpperInvariant();
        var words = System.Text.RegularExpressions.Regex.Split(value, @"[^A-Z0-9]+");
        bool Has(params string[] aliases) => words.Any(word => aliases.Contains(word));
        bool Pair(string first, string second) => Has(first) && Has(second);

        if (Has("BAGASI", "BAGGAGE", "LUGGAGE")) return "BAGASI";
        if (Has("HOTEL", "PENGINAPAN", "LODGING", "ACCOMMODATION")) return "HOTEL";
        if (Has("FREID", "FREIGHT", "FREIT") ||
            ((Has("KIRIM", "PENGIRIMAN", "COURIER", "KURIR", "ONGKIR") || Has("DELIVERY")) &&
             Has("DOKUMEN", "DOCUMENT", "DOCUMENTS"))) return "FREID_DOCUMENT";
        if (Has("TRANSPORT", "TRANSPORTASI", "TRANSPORTATION", "TAXI", "TAKSI", "OJEK", "GOJEK", "GRAB", "TOL", "PARKIR", "PARKING", "BBM", "BENSIN", "PESAWAT", "BUS") ||
            Pair("KERETA", "API")) return "TRANSPORT";
        return generic ? "OTHER" : GetClaimExpenseCategory(type);
    }

    public async Task<IActionResult> Detail(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return NotFound();

        var activeClaimStatus = await _context.TrxClaims
            .AsNoTracking()
            .Where(x => x.trx_invoice_id == id && x.status != "DELETED")
            .OrderByDescending(x => x.created_date).ThenByDescending(x => x.id)
            .Select(x => x.status)
            .FirstOrDefaultAsync();

        if (activeClaimStatus == ClaimUnderReview || activeClaimStatus == ClaimPendingApproval)
        {
            // New imports already have this flow. This also self-heals old
            // unprocessed invoices that do not yet have the fixed-user flow.
            await EnsureFixedApprovalFlowAsync(id);
        }

        var vm = await BuildInvoiceDetailViewModel(id, setViewBag: true);

        if (vm == null)
            return NotFound();

        return View(vm);
    }

    public async Task<IActionResult> Preview(string id, bool print = false)
    {
        if (string.IsNullOrWhiteSpace(id))
            return NotFound();

        var previewClaimStatus = await _context.TrxClaims
            .AsNoTracking()
            .Where(x => x.trx_invoice_id == id && x.status != "DELETED")
            .OrderByDescending(x => x.created_date).ThenByDescending(x => x.id)
            .Select(x => x.status)
            .FirstOrDefaultAsync();

        if (previewClaimStatus == ClaimUnderReview || previewClaimStatus == ClaimPendingApproval)
            await EnsureFixedApprovalFlowAsync(id);

        var vm = await BuildInvoiceDetailViewModel(id, setViewBag: true);

        if (vm == null)
            return NotFound();

        ViewBag.AutoPrint = print;

        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Process(string id, InvoiceStartProcessVM model)
    {
        return await StartProcess(id, model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartProcess(string id, InvoiceStartProcessVM model)
    {
        // Flow lama Finance -> Proses sudah dinonaktifkan.
        // Approval flow fixed user dibuat otomatis saat import invoice.
        // Setelah final submit mobile menghasilkan claim UNDER_REVIEW,
        // invoice langsung menunggu approval Level 1.
        if (string.IsNullOrWhiteSpace(id))
            return NotFound();

        await Task.CompletedTask;
        TempData["Error"] =
            "Flow Proses Finance sudah dinonaktifkan. Invoice dari mobile langsung masuk approval Level 1.";
        return RedirectToAction(nameof(Detail), new { id });
    }

    // An append-only audit record is stored in the same transaction as each Finance edit.
    private Task LogFinanceEditAsync(string invoiceId, string claimId, string itemType,
        string itemId, object before, object? after)
    {
        var previousJson = JsonSerializer.Serialize(before);
        var newJson = JsonSerializer.Serialize(after);
        var user = GetCurrentUser();
        return _context.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO public.trx_invoice_finance_change_log
                (id, invoice_id, claim_id, item_type, item_id,
                 before_value, after_value, changed_by, changed_date)
            VALUES ({Guid.NewGuid().ToString()}, {invoiceId}, {claimId},
                {itemType}, {itemId}, CAST({previousJson} AS jsonb),
                CAST({newJson} AS jsonb), {user}, CURRENT_TIMESTAMP);");
    }

    private static void ResetApprovalSteps(IEnumerable<TrxInvoiceApprovalFlow> steps, int fromLevel, string user, DateTime now)
    {
        foreach (var step in steps.Where(x => x.ApprovalLevel >= fromLevel))
        {
            step.Status = ApprovalFlowPending;
            step.ActionBy = null;
            step.ActionDate = null;
            step.RejectionReason = null;
            step.SignaturePath = null;
            step.UpdatedBy = user;
            step.UpdatedDate = now;
        }
    }

    private async Task<bool> IsFinanceDecisionPendingAsync(string invoiceId, string claimId)
    {
        var last = await _context.TrxInvoiceApprovals.AsNoTracking()
            .Where(x => x.TrxInvoiceId == invoiceId && x.TrxClaimId == claimId &&
                (x.ApprovalAction == "FINANCE_APPROVED" || x.ApprovalAction == "FINANCE_RETURNED" || x.ApprovalAction == "RETURNED_LEVEL_1"))
            .OrderByDescending(x => x.ApprovedDate).ThenByDescending(x => x.Id)
            .Select(x => x.ApprovalAction).FirstOrDefaultAsync();
        return last != "FINANCE_APPROVED";
    }

    // Finance-only adjustments are permitted before Level 1 has approved.
    // The auditor's submitted claim remains UNDER_REVIEW; subsequent approval reads the revised figures.
    private async Task<(trx_claim? claim, string? error)> GetEditableClaimAsync(string invoiceId)
    {
        if (!await HasRoleAsync("Finance"))
            return (null, "Hanya Finance yang dapat mengubah rincian klaim.");
        var invoice = await _context.TrxInvoices.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == invoiceId);
        if (invoice == null || invoice.Status != InvoiceInProgress)
            return (null, "Invoice tidak dalam status proses Finance.");
        var claim = await _context.TrxClaims
            .Where(x => x.trx_invoice_id == invoiceId && x.status != "DELETED")
            .OrderByDescending(x => x.created_date).ThenByDescending(x => x.id).FirstOrDefaultAsync();
        if (claim?.status != ClaimUnderReview)
            return (null, "Klaim hanya dapat diubah selama UNDER_REVIEW sebelum approval.");
        var steps = await _context.TrxInvoiceApprovalFlows.AsNoTracking()
            .Where(x => x.TrxInvoiceId == invoiceId).ToListAsync();
        if (steps.Count == 0 || steps.Any(x => x.Status != ApprovalFlowPending || x.ActionDate != null))
            return (null, "Approval sudah dimulai. Edit ditutup.");
        if (!await IsFinanceDecisionPendingAsync(invoiceId, claim.id))
            return (null, "Finance sudah menyetujui invoice. Edit ditutup.");
        return (claim, null);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateClaimExpense(string id, string expenseId, DateOnly expenseDate, decimal amount)
    {
        await using var financeTransaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (claim, error) = await GetEditableClaimAsync(id);
        if (error != null) { TempData["Error"] = error; return RedirectToAction(nameof(Detail), null, new { id }, "expense-details"); }
        if (!ModelState.IsValid || expenseDate == default || expenseDate.Year < 2000 || amount < 0 || amount > 100000000m)
        {
            TempData["Error"] = "Tanggal atau nominal expense tidak valid.";
            return RedirectToAction(nameof(Detail), null, new { id }, "expense-details");
        }
        var item = await _context.TrxClaimDetails
            .FirstOrDefaultAsync(x => x.id == expenseId && x.trx_claim_id == claim!.id);
        if (item == null) return NotFound();
        await LogFinanceEditAsync(id, claim!.id, "EXPENSE_UPDATE", item.id,
            new { item.expense_date, item.amount }, new { expense_date = expenseDate, amount });
        item.expense_date = expenseDate;
        item.amount = amount;
        item.updated_by = GetCurrentUser();
        item.updated_date = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);
        NormalizeDateTimesForPostgres();
        await _context.SaveChangesAsync();
        await financeTransaction.CommitAsync();
        TempData["Success"] = "Tanggal dan nominal expense diperbarui. Total invoice dihitung ulang.";
        return RedirectToAction(nameof(Detail), null, new { id }, "expense-details");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteClaimExpense(string id, string expenseId)
    {
        await using var financeTransaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (claim, error) = await GetEditableClaimAsync(id);
        if (error != null) { TempData["Error"] = error; return RedirectToAction(nameof(Detail), null, new { id }, "expense-details"); }
        var item = await _context.TrxClaimDetails
            .FirstOrDefaultAsync(x => x.id == expenseId && x.trx_claim_id == claim!.id);
        if (item == null) return NotFound();
        // Keep uploaded media for forensic/audit investigation; deleting one expense
        // must never delete another expense's evidence from the same category.
        await LogFinanceEditAsync(id, claim!.id, "EXPENSE_DELETE", item.id,
            new { item.expense_date, item.amount, item.description, item.claim_item_type }, (object?)null);
        _context.TrxClaimDetails.Remove(item);
        await _context.SaveChangesAsync();
        await financeTransaction.CommitAsync();
        TempData["Success"] = "Expense dihapus dari klaim. Evidence tetap tersimpan.";
        return RedirectToAction(nameof(Detail), null, new { id }, "expense-details");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateInvoiceItem(string id, string detailId, decimal auditFee, decimal lumpsumFee, decimal distanceKm, string lumpsumMode)
    {
        await using var financeTransaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (claim, error) = await GetEditableClaimAsync(id);
        if (error != null) { TempData["Error"] = error; return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details"); }
        if (!ModelState.IsValid || distanceKm < 0 || distanceKm > 40000m ||
            (lumpsumMode != "ZERO" && lumpsumMode != "LUMPSUM") ||
            auditFee < 0 || lumpsumFee < 0 || auditFee > 100000000m || lumpsumFee > 100000000m ||
            (lumpsumMode == "LUMPSUM" && lumpsumFee <= 0))
        {
            TempData["Error"] = "Nominal audit fee / lumpsum tidak valid.";
            return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details");
        }
        var item = await _context.TrxInvoiceDetails
            .FirstOrDefaultAsync(x => x.Id == detailId && x.TrxInvoiceId == id && x.Status == InvoiceDetailInProgress);
        if (item == null) return NotFound();
        if (item.IsDeleted) return BadRequest("Item sudah dihapus dari tagihan.");
        var audit = await _context.trx_audits.FirstOrDefaultAsync(x => x.id == item.TrxAuditId);
        if (audit == null) return NotFound();
        lumpsumFee = lumpsumMode == "ZERO" ? 0m : lumpsumFee;
        // Saving the row is an explicit Finance verification of the distance.
        await LogFinanceEditAsync(id, claim!.id, "INVOICE_ITEM_UPDATE", item.Id,
            new { item.AuditFee, item.LumpsumFee, item.IsDeleted, DistanceKm = audit.km_range, DistanceSource = audit.invoice_distance_source },
            new { AuditFee = auditFee, LumpsumFee = lumpsumFee, IsDeleted = false, DistanceKm = distanceKm, DistanceSource = "MANUAL" });
        audit.km_range = distanceKm;
        audit.invoice_distance_source = "MANUAL";
        audit.updated_by = GetCurrentUser();
        audit.updated_date = DateTime.Now;
        item.AuditFee = auditFee;
        item.LumpsumFee = lumpsumFee;
        item.IsDeleted = false;
        item.UpdatedBy = GetCurrentUser();
        item.UpdatedDate = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);
        NormalizeDateTimesForPostgres();
        await _context.SaveChangesAsync();
        await financeTransaction.CommitAsync();
        TempData["Success"] = "Audit fee dan lumpsum diperbarui.";
        return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteInvoiceItem(string id, string detailId)
    {
        await using var financeTransaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (claim, error) = await GetEditableClaimAsync(id);
        if (error != null) { TempData["Error"] = error; return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details"); }
        var item = await _context.TrxInvoiceDetails
            .FirstOrDefaultAsync(x => x.Id == detailId && x.TrxInvoiceId == id && x.Status == InvoiceDetailInProgress);
        if (item == null) return NotFound();
        await LogFinanceEditAsync(id, claim!.id, "INVOICE_ITEM_DELETE", item.Id,
            new { item.AuditFee, item.LumpsumFee, item.IsDeleted },
            new { AuditFee = 0m, LumpsumFee = 0m, IsDeleted = true });
        item.IsDeleted = true;
        item.AuditFee = 0m;
        item.LumpsumFee = 0m;
        item.UpdatedBy = GetCurrentUser();
        item.UpdatedDate = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);
        NormalizeDateTimesForPostgres();
        await _context.SaveChangesAsync();
        await financeTransaction.CommitAsync();
        TempData["Success"] = "Item SPBU dinonaktifkan dari tagihan (audit tetap terlacak).";
        return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CalculateMissingDistances(string id)
    {
        try
        {
            await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var (claim, error) = await GetEditableClaimAsync(id);
            if (error != null) { TempData["Error"] = error; return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details"); }
            var items = await (from d in _context.TrxInvoiceDetails
                               join a in _context.trx_audits on d.TrxAuditId equals a.id
                               where d.TrxInvoiceId == id && !d.IsDeleted
                               select new { Detail = d, Audit = a }).ToListAsync();
            var count = 0;
            foreach (var day in items.GroupBy(x => (x.Audit.audit_execution_time ?? x.Audit.created_date).Date))
            {
                var taken = day.Any(x => (x.Detail.LumpsumFee ?? 0m) > 0m);
                foreach (var item in day.OrderBy(x => x.Detail.TrxAuditId, StringComparer.Ordinal))
                {
                    var a = item.Audit;
                    if (a.km_range > 0m || (a.invoice_distance_source != null && a.invoice_distance_source != "MISSING")) continue;
                    if (string.IsNullOrWhiteSpace(a.app_user_id)) continue;
                    var road = await _context.Database.SqlQuery<decimal?>($"SELECT public.epas_invoice_road_km({a.app_user_id}, {a.spbu_id}) AS \"Value\"").SingleAsync();
                    var km = road ?? await _context.Database.SqlQuery<decimal?>($"SELECT public.epas_invoice_boundary_km({a.app_user_id}, {a.spbu_id}) AS \"Value\"").SingleAsync();
                    if (!km.HasValue) continue;
                    var old = new { DistanceKm = a.km_range, DistanceSource = a.invoice_distance_source, item.Detail.LumpsumFee };
                    a.km_range = km.Value;
                    a.invoice_distance_source = road.HasValue ? "ROAD_MASTER" : "BOUNDARY_ESTIMATE";
                    a.updated_by = GetCurrentUser(); a.updated_date = DateTime.Now;
                    // Preserve Finance overrides. A previously edited item is not automatically assigned lumpsum.
                    var edited = await _context.Database.SqlQuery<int>($@"SELECT count(*)::int AS ""Value"" FROM public.trx_invoice_finance_change_log WHERE invoice_id = {id} AND item_id = {item.Detail.Id} AND item_type = 'INVOICE_ITEM_UPDATE'").SingleAsync();
                    if (!taken && km.Value > 80m && edited == 0)
                    {
                        item.Detail.LumpsumFee = 400000m;
                        taken = true;
                    }
                    item.Detail.UpdatedBy = GetCurrentUser(); item.Detail.UpdatedDate = DateTime.Now;
                    await LogFinanceEditAsync(id, claim!.id, "DISTANCE_AUTO", item.Detail.Id, old,
                        new { DistanceKm = a.km_range, DistanceSource = a.invoice_distance_source, item.Detail.LumpsumFee });
                    count++;
                }
            }
            NormalizeDateTimesForPostgres();
            await _context.SaveChangesAsync();
            await tx.CommitAsync();
            TempData["Success"] = $"{count} jarak dihitung. Jika masih belum tersedia, lengkapi koordinat atau isi manual.";
        }
        catch (Exception) { TempData["Error"] = "Perhitungan jarak gagal. Periksa SQL/koordinat dan coba lagi."; }
        return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> FinanceDecision(string id, string decision, InvoiceApprovalPostVM model)
    {
        try
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var (claim, error) = await GetEditableClaimAsync(id);
            if (error != null) { TempData["Error"] = error; return RedirectToAction(nameof(Detail), new { id }); }
            if (decision != "approve" && decision != "return") return BadRequest();
            var reason = model?.RejectionReason?.Trim();
            if (decision == "return" && string.IsNullOrWhiteSpace(reason))
            {
                TempData["Error"] = "Alasan tidak setuju wajib diisi.";
                return RedirectToAction(nameof(Detail), new { id });
            }
            var invoice = await _context.TrxInvoices.FirstAsync(x => x.Id == id);
            var details = await _context.TrxInvoiceDetails.Where(x => x.TrxInvoiceId == id).ToListAsync();
            if (details.Count == 0 || details.Any(x => x.Status != InvoiceDetailInProgress))
                return BadRequest("Detail invoice tidak berada pada tahap review.");
            await SeedInvoiceFeesFromAuditsAsync(details);
            if (decision == "approve")
            {
                var activeAuditIds = details.Where(x => !x.IsDeleted).Select(x => x.TrxAuditId).ToList();
                if (await _context.trx_audits.AnyAsync(a => activeAuditIds.Contains(a.id) &&
                    (a.invoice_distance_source == "MISSING" || a.invoice_distance_source == "BOUNDARY_ESTIMATE" ||
                     (a.invoice_distance_source == null && a.km_range == 0m))))
                {
                    TempData["Error"] = "Jarak kosong/estimasi garis lurus wajib diverifikasi Finance: koreksi jarak aktual dan klik Simpan pada baris terkait.";
                    return RedirectToAction(nameof(Detail), null, new { id }, "spbu-details");
                }
                var validation = await ValidateExpenseClaimsAsync(claim!.id);
                if (validation != null) { TempData["Error"] = validation; return RedirectToAction(nameof(Detail), new { id }); }
            }
            var snapshot = await BuildApprovalSnapshot(invoice, claim!, details,
                decision == "approve" ? "FINANCE_APPROVED" : "FINANCE_RETURNED",
                decision == "return" ? reason : null);
            _context.TrxInvoiceApprovals.Add(snapshot);
            var now = DateTime.Now;
            invoice.UpdatedBy = GetCurrentUser();
            invoice.UpdatedDate = now;
            claim!.updated_by = GetCurrentUser();
            claim.updated_date = now;
            if (decision == "return")
            {
                // Existing mobile contract: REJECTED exposes rejection reason and edit action.
                // The auditor resubmits the SAME claim ID, never creates a second claim.
                claim.status = ClaimRejected;
                claim.completed_date = null;
                invoice.Status = InvoiceRejected;
                invoice.CompletedDate = null;
                foreach (var detail in details)
                {
                    detail.Status = InvoiceDetailNotClaimed;
                    detail.UpdatedBy = GetCurrentUser();
                    detail.UpdatedDate = now;
                }
                var steps = await _context.TrxInvoiceApprovalFlows.Where(x => x.TrxInvoiceId == id).ToListAsync();
                ResetApprovalSteps(steps, 1, GetCurrentUser(), now);
            }
            NormalizeDateTimesForPostgres();
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            TempData["Success"] = decision == "approve" ? "Finance setuju. Lanjut ke approval Level 1." : "Invoice dikembalikan kepada Auditor untuk revisi.";
        }
        catch (Exception ex)
        {
            HttpContext.RequestServices.GetRequiredService<ILogger<InvoiceController>>()
                .LogError(ex, "Finance decision {Decision} failed for invoice {InvoiceId}", decision, id);
            TempData["Error"] = "Keputusan Finance gagal disimpan. Muat ulang invoice dan coba lagi.";
        }
        return RedirectToAction(nameof(Detail), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(string id, InvoiceApprovalPostVM model)
    {
        var invoiceId = ResolveInvoiceId(id, model);

        try
        {
            if (string.IsNullOrWhiteSpace(invoiceId))
                return NotFound();

            await using var approvalTransaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var invoice = await _context.TrxInvoices
                .FirstOrDefaultAsync(x => x.Id == invoiceId);

            if (invoice == null)
                return NotFound();

            var claim = await _context.TrxClaims
                .Where(x => x.trx_invoice_id == invoiceId && x.status != "DELETED")
                .OrderByDescending(x => x.created_date).ThenByDescending(x => x.id)
                .FirstOrDefaultAsync();

            if (claim == null)
            {
                TempData["Error"] = "Data claim tidak ditemukan.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            var invoiceDetails = await _context.TrxInvoiceDetails
                .Where(x => x.TrxInvoiceId == invoiceId)
                .ToListAsync();

            if (!invoiceDetails.Any())
            {
                TempData["Error"] = "Detail invoice tidak ditemukan.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            if (invoice.Status != InvoiceInProgress ||
                invoiceDetails.Any(x => x.Status != InvoiceDetailInProgress) ||
                (claim.status != ClaimUnderReview && claim.status != ClaimPendingApproval))
            {
                TempData["Error"] = "Invoice belum berada pada tahap approval.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            await EnsureFixedApprovalFlowAsync(invoiceId);

            var flowSteps = await _context.TrxInvoiceApprovalFlows
                .Where(x => x.TrxInvoiceId == invoiceId)
                .OrderBy(x => x.ApprovalLevel)
                .ToListAsync();

            if (flowSteps.Count == 0)
            {
                TempData["Error"] = "Invoice belum memiliki approval flow fixed user.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            if (flowSteps.All(x => x.Status == ApprovalFlowPending && x.ActionDate == null)
                && await IsFinanceDecisionPendingAsync(invoiceId, claim.id))
            {
                TempData["Error"] = "Invoice harus disetujui Finance terlebih dahulu.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            var pendingStep = flowSteps
                .FirstOrDefault(x => x.Status == ApprovalFlowPending);

            string? currentUserId = null;

            if (flowSteps.Any())
            {
                if (pendingStep == null)
                {
                    TempData["Error"] = "Tidak ada level approval yang sedang menunggu.";
                    return RedirectToAction(nameof(Detail), new { id = invoiceId });
                }

                currentUserId = await GetCurrentAppUserIdAsync();
                if (string.IsNullOrWhiteSpace(currentUserId) ||
                    !string.Equals(currentUserId, pendingStep.ApproverUserId, StringComparison.OrdinalIgnoreCase))
                {
                    TempData["Error"] =
                        $"Invoice saat ini menunggu approval level {pendingStep.ApprovalLevel} oleh approver yang telah dipilih.";
                    return RedirectToAction(nameof(Detail), new { id = invoiceId });
                }
            }

            // Mobile submit langsung ke approval. Nilai claim divalidasi dan
            // fee audit/lumpsum diseed otomatis sebelum approver pertama bertindak.
            var expenseValidationError = await ValidateExpenseClaimsAsync(claim.id);
            if (expenseValidationError != null)
            {
                TempData["Error"] = expenseValidationError;
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            await SeedInvoiceFeesFromAuditsAsync(invoiceDetails);

            var now = DateTime.Now;
            var currentUser = GetCurrentUser();

            if (pendingStep != null)
            {
                pendingStep.Status = ApprovalFlowApproved;
                pendingStep.ActionBy = currentUser;
                pendingStep.ActionDate = now;
                pendingStep.SignaturePath = await GetUserSignaturePathAsync(currentUserId);
                pendingStep.UpdatedBy = currentUser;
                pendingStep.UpdatedDate = now;
            }

            var approvalAction = pendingStep == null
                ? "APPROVED"
                : $"APPROVED_LEVEL_{pendingStep.ApprovalLevel}";

            var approvalSnapshot = await BuildApprovalSnapshot(
                invoice,
                claim,
                invoiceDetails,
                approvalAction,
                null
            );

            _context.TrxInvoiceApprovals.Add(approvalSnapshot);

            var hasNextPending = flowSteps.Any(x =>
                x != pendingStep &&
                x.Status == ApprovalFlowPending);

            if (flowSteps.Any() && hasNextPending)
            {
                // Intermediate approval: claim moves/stays PENDING_APPROVAL until final level.
                invoice.Status = InvoiceInProgress;
                invoice.UpdatedBy = currentUser;
                invoice.UpdatedDate = now;

                claim.status = ClaimPendingApproval;
                claim.updated_by = currentUser;
                claim.updated_date = now;

                foreach (var detail in invoiceDetails)
                {
                    detail.Status = InvoiceDetailInProgress;
                    detail.UpdatedBy = currentUser;
                    detail.UpdatedDate = now;
                }

                NormalizeDateTimesForPostgres();
                await _context.SaveChangesAsync();
                await approvalTransaction.CommitAsync();

                var nextStep = flowSteps
                    .Where(x => x.Status == ApprovalFlowPending)
                    .OrderBy(x => x.ApprovalLevel)
                    .First();

                TempData["Success"] =
                    $"Approval level {pendingStep!.ApprovalLevel} berhasil. Lanjut ke level {nextStep.ApprovalLevel}.";

                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            // Final approval Level 3.
            invoice.Status = InvoiceCompleted;
            invoice.CompletedDate = now;
            invoice.UpdatedBy = currentUser;
            invoice.UpdatedDate = now;

            claim.status = ClaimApproved;
            claim.completed_date = now;
            claim.updated_by = currentUser;
            claim.updated_date = now;

            foreach (var detail in invoiceDetails)
            {
                // Final status is derived from the auto-seeded invoice amounts.
                var isDeleted = detail.IsDeleted || (detail.AuditFee == 0m && (detail.LumpsumFee ?? 0m) == 0m);

                detail.Status = isDeleted
                    ? InvoiceDetailNotClaimed
                    : InvoiceDetailClaimed;

                detail.UpdatedBy = currentUser;
                detail.UpdatedDate = now;
            }

            NormalizeDateTimesForPostgres();
            await _context.SaveChangesAsync();
            await approvalTransaction.CommitAsync();

            TempData["Success"] =
                "Seluruh level approval selesai. Invoice berhasil disetujui.";

            return RedirectToAction(nameof(Detail), new { id = invoiceId });
        }
        catch (Exception ex)
        {
            TempData["Error"] = "Gagal approve invoice: " + ex.Message;

            if (ex.InnerException != null)
                TempData["Error"] += " | Inner: " + ex.InnerException.Message;

            return RedirectToAction(nameof(Detail), new { id = invoiceId ?? id ?? model?.Id });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reject(string id, InvoiceApprovalPostVM model)
    {
        var invoiceId = ResolveInvoiceId(id, model);

        try
        {
            if (string.IsNullOrWhiteSpace(invoiceId))
                return NotFound();

            if (string.IsNullOrWhiteSpace(model?.RejectionReason))
            {
                TempData["Error"] = "Alasan ditolak wajib diisi.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            await using var approvalTransaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var invoice = await _context.TrxInvoices
                .FirstOrDefaultAsync(x => x.Id == invoiceId);

            if (invoice == null)
                return NotFound();

            var claim = await _context.TrxClaims
                .Where(x => x.trx_invoice_id == invoiceId && x.status != "DELETED")
                .OrderByDescending(x => x.created_date).ThenByDescending(x => x.id)
                .FirstOrDefaultAsync();

            if (claim == null)
            {
                TempData["Error"] = "Data claim tidak ditemukan.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            var invoiceDetails = await _context.TrxInvoiceDetails
                .Where(x => x.TrxInvoiceId == invoiceId)
                .ToListAsync();

            if (!invoiceDetails.Any())
            {
                TempData["Error"] = "Detail invoice tidak ditemukan.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            if (invoice.Status != InvoiceInProgress ||
                invoiceDetails.Any(x => x.Status != InvoiceDetailInProgress) ||
                (claim.status != ClaimUnderReview && claim.status != ClaimPendingApproval))
            {
                TempData["Error"] = "Invoice belum berada pada tahap approval.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            await EnsureFixedApprovalFlowAsync(invoiceId);

            var flowSteps = await _context.TrxInvoiceApprovalFlows
                .Where(x => x.TrxInvoiceId == invoiceId)
                .OrderBy(x => x.ApprovalLevel)
                .ToListAsync();

            if (flowSteps.Count == 0)
            {
                TempData["Error"] = "Invoice belum memiliki approval flow fixed user.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            if (flowSteps.All(x => x.Status == ApprovalFlowPending && x.ActionDate == null)
                && await IsFinanceDecisionPendingAsync(invoiceId, claim.id))
            {
                TempData["Error"] = "Invoice harus disetujui Finance terlebih dahulu.";
                return RedirectToAction(nameof(Detail), new { id = invoiceId });
            }

            var pendingStep = flowSteps
                .FirstOrDefault(x => x.Status == ApprovalFlowPending);

            string? currentUserId = null;

            if (flowSteps.Any())
            {
                if (pendingStep == null)
                {
                    TempData["Error"] = "Tidak ada level approval yang sedang menunggu.";
                    return RedirectToAction(nameof(Detail), new { id = invoiceId });
                }

                currentUserId = await GetCurrentAppUserIdAsync();
                if (string.IsNullOrWhiteSpace(currentUserId) ||
                    !string.Equals(currentUserId, pendingStep.ApproverUserId, StringComparison.OrdinalIgnoreCase))
                {
                    TempData["Error"] =
                        $"Invoice saat ini menunggu approval level {pendingStep.ApprovalLevel} oleh approver yang telah dipilih.";
                    return RedirectToAction(nameof(Detail), new { id = invoiceId });
                }
            }

            var now = DateTime.Now;
            var currentUser = GetCurrentUser();
            var rejectionReason = model.RejectionReason.Trim();
            var level = pendingStep!.ApprovalLevel;
            // Snapshot is append-only. Reset only the live workflow, never history.
            await SeedInvoiceFeesFromAuditsAsync(invoiceDetails);
            _context.TrxInvoiceApprovals.Add(await BuildApprovalSnapshot(
                invoice, claim, invoiceDetails, $"RETURNED_LEVEL_{level}", rejectionReason));
            ResetApprovalSteps(flowSteps, Math.Max(1, level - 1), currentUser, now);

            invoice.Status = InvoiceInProgress;
            invoice.CompletedDate = null;
            invoice.UpdatedBy = currentUser;
            invoice.UpdatedDate = now;
            claim.status = level == 1 ? ClaimUnderReview : ClaimPendingApproval;
            claim.completed_date = null;
            claim.updated_by = currentUser;
            claim.updated_date = now;
            foreach (var detail in invoiceDetails)
            {
                detail.Status = InvoiceDetailInProgress;
                detail.UpdatedBy = currentUser;
                detail.UpdatedDate = now;
            }

            NormalizeDateTimesForPostgres();
            await _context.SaveChangesAsync();
            await approvalTransaction.CommitAsync();
            TempData["Success"] = level == 1
                ? "Invoice dikembalikan ke Finance untuk review ulang."
                : $"Invoice dikembalikan dari level {level} ke level {level - 1}.";

            return RedirectToAction(nameof(Detail), new { id = invoiceId });
        }
        catch (Exception ex)
        {
            TempData["Error"] = "Gagal reject invoice: " + ex.Message;

            if (ex.InnerException != null)
                TempData["Error"] += " | Inner: " + ex.InnerException.Message;

            return RedirectToAction(nameof(Detail), new { id = invoiceId ?? id ?? model?.Id });
        }
    }

    public async Task<IActionResult> Export(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return NotFound();

        var exportClaimStatus = await _context.TrxClaims
            .AsNoTracking()
            .Where(x => x.trx_invoice_id == id && x.status != "DELETED")
            .OrderByDescending(x => x.created_date).ThenByDescending(x => x.id)
            .Select(x => x.status)
            .FirstOrDefaultAsync();

        if (exportClaimStatus == ClaimUnderReview || exportClaimStatus == ClaimPendingApproval)
            await EnsureFixedApprovalFlowAsync(id);

        var vm = await BuildInvoiceDetailViewModel(id, setViewBag: true);

        if (vm == null)
            return NotFound();

        var claimExpenseAmounts = ViewBag.ClaimExpenseAmounts as Dictionary<string, decimal>
            ?? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        decimal ExpenseAmount(string key) =>
            claimExpenseAmounts.TryGetValue(key, out var amount) ? amount : 0m;

        string ApprovalName(int level, string fallback)
        {
            var step = vm.ApprovalSteps?.FirstOrDefault(x => x.ApprovalLevel == level);
            if (step == null)
                return fallback;

            return string.IsNullOrWhiteSpace(step.ApproverName)
                ? step.ApproverUsername
                : step.ApproverName;
        }

        string ApprovalDate(int level)
        {
            var step = vm.ApprovalSteps?.FirstOrDefault(x => x.ApprovalLevel == level);
            return step?.ActionDate?.ToString("dd/MM/yyyy") ?? "";
        }

        string ApprovalStatus(int level)
        {
            var step = vm.ApprovalSteps?.FirstOrDefault(x => x.ApprovalLevel == level);
            return step?.Status ?? "PENDING";
        }

        using var workbook = new XLWorkbook();
        var allLines = vm.PrintLines ?? new List<InvoicePrintLineVM>();
        var printPages = InvoicePrintPagination.Split(allLines);
        var previousCount = 0;
        for (var pageIndex = 0; pageIndex < printPages.Count; pageIndex++)
        {
            var isLastPage = pageIndex == printPages.Count - 1;
            var lines = printPages[pageIndex];
            var ws = workbook.Worksheets.Add(pageIndex == 0 ? "Invoice" : $"Invoice {pageIndex + 1}");

            const int lastColumn = 17; // A:Q - sama dengan tabel Preview.
            var yellow = XLColor.FromHtml("#FFF200");
            var lightGray = XLColor.FromHtml("#F3F4F6");

            ws.Style.Font.FontName = "Arial";
            ws.Style.Font.FontSize = 9;
            ws.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            // ===== Header =====
            ws.Range(1, 1, 2, 6).Merge();
            ws.Cell(1, 1).Value = "PT Citrabuana Indoloka";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(1, 1).Style.Font.FontSize = 16;
            ws.Cell(1, 1).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            ws.Range(3, 1, 3, 6).Merge();
            ws.Cell(3, 1).Value = "In association with Intertek";
            ws.Cell(3, 1).Style.Font.FontSize = 8;

            ws.Range(1, 7, 3, 12).Merge();
            ws.Cell(1, 7).Value = "INVOICE";
            ws.Cell(1, 7).Style.Font.Bold = true;
            ws.Cell(1, 7).Style.Font.FontSize = 20;
            ws.Cell(1, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(1, 7).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            ws.Range(1, 13, 3, 17).Merge();
            ws.Cell(1, 13).Value = $"INVOICE NO. : {vm.InvoiceNo}";
            ws.Cell(1, 13).Style.Fill.BackgroundColor = yellow;
            ws.Cell(1, 13).Style.Font.Bold = true;
            ws.Cell(1, 13).Style.Font.FontSize = 9;
            ws.Cell(1, 13).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(1, 13).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            var info = new[]
            {
            ("Name (Auditor)", $"{vm.EmployeeName} (ID: {vm.AuditorCode})"),
            ("Period", vm.Period),
            ("Kind of Job", vm.Job),
            ("Homebase", vm.Homebase)
        };

            for (var i = 0; i < info.Length; i++)
            {
                var row = 5 + i;
                ws.Range(row, 1, row, 2).Merge();
                ws.Cell(row, 1).Value = info[i].Item1;
                ws.Cell(row, 1).Style.Font.Bold = true;

                ws.Range(row, 3, row, 7).Merge();
                ws.Cell(row, 3).Value = info[i].Item2 ?? "";
                ws.Range(row, 3, row, 7).Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            }

            ws.Range(5, 13, 5, 14).Merge();
            ws.Cell(5, 13).Value = "Status";
            ws.Cell(5, 13).Style.Font.Bold = true;
            ws.Range(5, 15, 5, 17).Merge();
            ws.Cell(5, 15).Value = ViewBag.ClaimStatusLabel?.ToString() ?? vm.Status;
            ws.Cell(5, 15).Style.Font.Bold = true;

            // ===== Main invoice table =====
            const int header1 = 10;
            const int header2 = 11;
            ws.Range(header1, 1, header2, 1).Merge().Value = "Nomor";
            ws.Range(header1, 2, header2, 2).Merge().Value = "Date";
            ws.Range(header1, 3, header2, 5).Merge().Value = "Details of Expense (Purpose, staff or others present)";
            ws.Range(header1, 6, header2, 6).Merge().Value = "Contract / Cost Centre";
            ws.Range(header1, 7, header2, 8).Merge().Value = "TOTAL EXPENSE";
            ws.Range(header1, 9, header1, 17).Merge().Value = "Descriptions";

            ws.Cell(header2, 9).Value = "Audit Fee";
            ws.Cell(header2, 10).Value = "Lumpsum";
            ws.Range(header2, 11, header2, 12).Merge().Value = "BPJS Kesehatan";
            ws.Range(header2, 13, header2, 14).Merge().Value = "BPJS Ketenagakerjaan";
            ws.Cell(header2, 15).Value = "Vehicle Maintenance";
            ws.Cell(header2, 16).Value = "Internet Data";
            ws.Cell(header2, 17).Value = "Others";

            var headerRange = ws.Range(header1, 1, header2, lastColumn);
            headerRange.Style.Font.Bold = true;
            headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            headerRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            headerRange.Style.Alignment.WrapText = true;
            headerRange.Style.Fill.BackgroundColor = lightGray;
            SetAllBorders(headerRange);

            var displayRows = isLastPage ? Math.Max(lines.Count, InvoicePrintPagination.FinalPageRows) : lines.Count;
            var firstDataRow = 12;

            for (var i = 0; i < displayRows; i++)
            {
                var row = firstDataRow + i;
                var line = i < lines.Count ? lines[i] : null;

                if (line != null)
                {
                    ws.Cell(row, 1).Value = previousCount + i + 1;
                    ws.Cell(row, 2).Value = line.Date;
                    ws.Cell(row, 2).Style.DateFormat.Format = "dd/MM/yyyy";
                    ws.Range(row, 3, row, 5).Merge().Value = line.Description ?? "";
                    ws.Cell(row, 6).Value = "102";
                    ws.Range(row, 7, row, 8).Merge().Value = line.Total;
                    ws.Cell(row, 9).Value = line.AuditFee;
                    ws.Cell(row, 10).Value = line.Lumpsum;
                    ws.Range(row, 11, row, 12).Merge().Value = line.BpjsKesehatan;
                    ws.Range(row, 13, row, 14).Merge().Value = line.BpjsKetenagakerjaan;
                    ws.Cell(row, 15).Value = line.VehicleMaintenance;
                    ws.Cell(row, 16).Value = line.Internet;
                    ws.Cell(row, 17).Value = line.Other;

                    foreach (var col in new[] { 7, 9, 10, 11, 13, 15, 16, 17 })
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0";
                }
                else
                {
                    ws.Range(row, 3, row, 5).Merge();
                    ws.Range(row, 7, row, 8).Merge();
                    ws.Range(row, 11, row, 12).Merge();
                    ws.Range(row, 13, row, 14).Merge();
                }

                ws.Row(row).Height = 16;
                var dataRange = ws.Range(row, 1, row, lastColumn);
                dataRange.Style.Alignment.WrapText = true;
                SetAllBorders(dataRange);
            }

            var summaryRow = firstDataRow + displayRows;

            var lastPrintRow = summaryRow;
            if (!isLastPage)
            {
                ws.Range(summaryRow, 1, summaryRow, 6).Merge().Value = "Continued on next page";
                ws.Range(summaryRow, 7, summaryRow, lastColumn).Merge().Value = $"Page {pageIndex + 1} of {printPages.Count}";
                SetAllBorders(ws.Range(summaryRow, 1, summaryRow, lastColumn));
            }
            else
            {
                // Brought forward
                ws.Range(summaryRow, 3, summaryRow, 6).Merge().Value = "Brought forward from continuation sheet";
                var carried = allLines.Take(previousCount).ToList();
                ws.Range(summaryRow, 7, summaryRow, 8).Merge().Value = carried.Sum(x => x.Total);
                ws.Cell(summaryRow, 9).Value = carried.Sum(x => x.AuditFee);
                ws.Cell(summaryRow, 10).Value = carried.Sum(x => x.Lumpsum);
                ws.Range(summaryRow, 11, summaryRow, 12).Merge().Value = carried.Sum(x => x.BpjsKesehatan);
                ws.Range(summaryRow, 13, summaryRow, 14).Merge().Value = carried.Sum(x => x.BpjsKetenagakerjaan);
                ws.Cell(summaryRow, 15).Value = carried.Sum(x => x.VehicleMaintenance);
                ws.Cell(summaryRow, 16).Value = carried.Sum(x => x.Internet);
                ws.Cell(summaryRow, 17).Value = carried.Sum(x => x.Other);
                foreach (var col in new[] { 7, 9, 10, 11, 13, 15, 16, 17 })
                    ws.Cell(summaryRow, col).Style.NumberFormat.Format = "#,##0";
                SetAllBorders(ws.Range(summaryRow, 1, summaryRow, lastColumn));

                // Totals
                summaryRow++;
                ws.Range(summaryRow, 3, summaryRow, 6).Merge().Value = "TOTAL / CARRIED FORWARD";
                ws.Range(summaryRow, 7, summaryRow, 8).Merge().Value = vm.TotalExpense;
                ws.Cell(summaryRow, 9).Value = vm.TotalAuditFee;
                ws.Cell(summaryRow, 10).Value = vm.TotalLumpsum;
                ws.Range(summaryRow, 11, summaryRow, 12).Merge().Value = ExpenseAmount("BPJS_KESEHATAN");
                ws.Range(summaryRow, 13, summaryRow, 14).Merge().Value = ExpenseAmount("BPJS_KETENAGAKERJAAN");
                ws.Cell(summaryRow, 15).Value = ExpenseAmount("VEHICLE_MAINTENANCE");
                ws.Cell(summaryRow, 16).Value = ExpenseAmount("INTERNET");
                ws.Cell(summaryRow, 17).Value = ExpenseAmount("OTHER");
                ws.Range(summaryRow, 1, summaryRow, lastColumn).Style.Font.Bold = true;
                foreach (var col in new[] { 7, 9, 10, 11, 13, 15, 16, 17 })
                    ws.Cell(summaryRow, col).Style.NumberFormat.Format = "#,##0";
                SetAllBorders(ws.Range(summaryRow, 1, summaryRow, lastColumn));

                var amountDue = vm.TotalExpense - vm.LessDirectCharges - vm.LessAdvances;
                foreach (var summary in new[]
                {
            ("LESS DIRECT CHARGES", vm.LessDirectCharges),
            ("LESS ADVANCES", vm.LessAdvances),
            ("AMOUNT DUE TO/FROM EMPLOYEE", amountDue)
        })
                {
                    summaryRow++;
                    ws.Range(summaryRow, 3, summaryRow, 6).Merge().Value = summary.Item1;
                    ws.Range(summaryRow, 7, summaryRow, 8).Merge().Value = summary.Item2;
                    ws.Range(summaryRow, 3, summaryRow, 8).Style.Font.Bold = true;
                    ws.Cell(summaryRow, 7).Style.NumberFormat.Format = "#,##0";
                    SetAllBorders(ws.Range(summaryRow, 1, summaryRow, lastColumn));
                }

                // ===== Statement / notes =====
                var statementRow = summaryRow + 2;
                ws.Range(statementRow, 10, statementRow, 17).Merge().Value = "Report Statement";
                ws.Range(statementRow, 10, statementRow, 17).Style.Font.Bold = true;
                ws.Range(statementRow + 1, 10, statementRow + 3, 17).Merge().Value =
                    "The expenses submitted herein are a true and accurate record of prudent costs necessarily incurred on behalf of Intertek. " +
                    "These costs are supported by original receipts wherever possible and have not previously been reimbursed.";
                ws.Range(statementRow + 1, 10, statementRow + 3, 17).Style.Alignment.WrapText = true;
                ws.Range(statementRow + 1, 10, statementRow + 3, 17).Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;

                var notesRow = statementRow + 5;
                ws.Range(notesRow, 1, notesRow, 8).Merge().Value = "Claimant";
                ws.Range(notesRow, 1, notesRow, 8).Style.Font.Bold = true;
                ws.Range(notesRow + 1, 1, notesRow + 2, 8).Merge().Value =
                    "Receipts/invoices for the above are properly documented, attached and cross-referenced.";
                ws.Range(notesRow + 1, 1, notesRow + 2, 8).Style.Alignment.WrapText = true;

                ws.Range(notesRow + 3, 1, notesRow + 3, 8).Merge().Value = "Accountant / Authoriser";
                ws.Range(notesRow + 3, 1, notesRow + 3, 8).Style.Font.Bold = true;
                ws.Range(notesRow + 4, 1, notesRow + 5, 8).Merge().Value =
                    "Checked calculations, reasonableness, receipts, dates and supporting documents. Approver may approve or reject the claim.";
                ws.Range(notesRow + 4, 1, notesRow + 5, 8).Style.Alignment.WrapText = true;

                // ===== Bank detail =====
                var bottomRow = notesRow + 7;
                ws.Range(bottomRow, 1, bottomRow, 6).Merge().Value = "Please transfer to:";
                ws.Range(bottomRow, 1, bottomRow, 6).Style.Font.Bold = true;
                ws.Range(bottomRow, 1, bottomRow, 6).Style.Font.Underline = XLFontUnderlineValues.Single;

                var bankRows = new[]
                {
            ("NAME", vm.BankOwner ?? ""),
            ("Bank", vm.BankName ?? ""),
            ("A/C No.", vm.BankAccount ?? "")
        };
                for (var i = 0; i < bankRows.Length; i++)
                {
                    var row = bottomRow + 1 + i;
                    ws.Range(row, 1, row, 2).Merge().Value = bankRows[i].Item1;
                    ws.Range(row, 3, row, 6).Merge().Value = bankRows[i].Item2;
                    ws.Range(row, 1, row, 6).Style.Fill.BackgroundColor = yellow;
                    ws.Range(row, 1, row, 2).Style.Font.Bold = true;
                    SetAllBorders(ws.Range(row, 1, row, 6));
                }

                // ===== Signatures / approval =====
                ws.Range(bottomRow, 9, bottomRow, 17).Merge().Value = "Signed:";
                var signatureStart = bottomRow + 1;
                var signatureBlocks = new[]
                {
            (Name: vm.EmployeeName ?? "-", Role: "Requestor", Date: vm.ClaimDate.ToString("dd/MM/yyyy"), Status: "SUBMITTED"),
            (Name: ApprovalName(1, "tri.handayani"), Role: "Approval Level 1", Date: ApprovalDate(1), Status: ApprovalStatus(1)),
            (Name: ApprovalName(2, "rommy.irawan"), Role: "Approval Level 2", Date: ApprovalDate(2), Status: ApprovalStatus(2)),
            (Name: ApprovalName(3, "sabar.kembaren"), Role: "Approval Level 3", Date: ApprovalDate(3), Status: ApprovalStatus(3))
        };

                for (var i = 0; i < signatureBlocks.Length; i++)
                {
                    var block = signatureBlocks[i];
                    var isLeft = i % 2 == 0;
                    var pairRow = signatureStart + (i / 2) * 4;
                    var startCol = isLeft ? 9 : 14;
                    var endCol = isLeft ? 13 : 17;

                    ws.Range(pairRow, startCol, pairRow, endCol).Merge().Value = block.Name;
                    ws.Range(pairRow, startCol, pairRow, endCol).Style.Font.Bold = true;
                    ws.Range(pairRow, startCol, pairRow, endCol).Style.Border.BottomBorder = XLBorderStyleValues.Thin;
                    ws.Range(pairRow + 1, startCol, pairRow + 1, endCol).Merge().Value = block.Role;
                    ws.Range(pairRow + 2, startCol, pairRow + 2, endCol).Merge().Value =
                        string.IsNullOrWhiteSpace(block.Date) ? block.Status : $"{block.Status} · {block.Date}";
                    ws.Range(pairRow + 2, startCol, pairRow + 2, endCol).Style.Font.FontSize = 8;
                }

                lastPrintRow = signatureStart + 6;
            }
            // ===== Widths / print =====
            ws.Column(1).Width = 6;
            ws.Column(2).Width = 11;
            ws.Column(3).Width = 15;
            ws.Column(4).Width = 15;
            ws.Column(5).Width = 15;
            ws.Column(6).Width = 10;
            ws.Column(7).Width = 5;
            ws.Column(8).Width = 12;
            ws.Column(9).Width = 12;
            ws.Column(10).Width = 12;
            ws.Column(11).Width = 8;
            ws.Column(12).Width = 10;
            ws.Column(13).Width = 8;
            ws.Column(14).Width = 10;
            ws.Column(15).Width = 14;
            ws.Column(16).Width = 12;
            ws.Column(17).Width = 12;

            ws.Rows(1, 3).Height = 20;
            ws.Row(1).Height = 26;
            ws.Row(header1).Height = 24;
            ws.Row(header2).Height = 30;

            ws.ShowGridLines = false;
            ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
            ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
            // One sheet = one physical page; footer and signatures cannot split.
            ws.PageSetup.FitToPages(1, 1);
            ws.PageSetup.PrintAreas.Add(ws.Range(1, 1, lastPrintRow, lastColumn).RangeAddress.ToString());
            ws.PageSetup.Margins.Left = 0.25;
            ws.PageSetup.Margins.Right = 0.25;
            ws.PageSetup.Margins.Top = 0.30;
            ws.PageSetup.Margins.Bottom = 0.30;
            ws.PageSetup.CenterHorizontally = true;
            previousCount += lines.Count;
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        var fileName = $"invoice-{SanitizeFileName(vm.InvoiceNo)}.xlsx";

        return File(
            stream.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    private static void SetAllBorders(IXLRange range)
    {
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
    }

    public IActionResult DownloadPdf(string id)
    {
        return RedirectToAction(nameof(Preview), new { id, print = true });
    }

    public string GetInvoiceStatusLabel(string status)
    {
        return status switch
        {
            InvoiceNotClaimed => "Belum Diklaim",
            InvoiceInProgress => "Diproses",
            InvoiceCompleted => "Selesai",
            InvoiceRejected => "Ditolak",
            _ => status ?? "-"
        };
    }

    public string GetStatusLabel(string status)
    {
        return GetInvoiceStatusLabel(status);
    }

    public string GetClaimStatusLabel(string status)
    {
        return status switch
        {
            ClaimInProgressSubmit => "Menunggu Revisi / Submit Auditor",
            ClaimUnderReview => "Menunggu Approval",
            ClaimPendingApproval => "Menunggu Approval",
            ClaimApproved => "Disetujui",
            ClaimRejected => "Ditolak",
            _ => status ?? "-"
        };
    }

    private async Task<InvoiceDetailViewModel> BuildInvoiceDetailViewModel(string id, bool setViewBag)
    {
        var invoice = await _context.TrxInvoices
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id);

        if (invoice == null)
            return null;

        var claim = await _context.TrxClaims
            .AsNoTracking()
            .Where(x => x.trx_invoice_id == id && x.status != "DELETED")
            .OrderByDescending(x => x.created_date).ThenByDescending(x => x.id)
            .FirstOrDefaultAsync();

        if (claim == null)
            return null;

        var claimExpenseDetails = await _context.TrxClaimDetails
            .AsNoTracking()
            .Where(x => x.trx_claim_id == claim.id)
            .OrderBy(x => x.created_date)
            .Select(x => new
            {
                x.id,
                x.claim_item_type,
                x.description,
                x.expense_date,
                x.created_date,
                amount = (decimal?)x.amount ?? 0m
            })
            .ToListAsync();

        var claimExpenseAmount = claimExpenseDetails.Sum(x => x.amount);

        var claimExpenseAmounts = claimExpenseDetails
            .GroupBy(x => GetClaimExpenseCategory(
                string.IsNullOrWhiteSpace(x.claim_item_type) ? x.description : x.claim_item_type))
            .ToDictionary(
                x => x.Key,
                x => x.Sum(y => y.amount),
                StringComparer.OrdinalIgnoreCase
            );

        var rawDetails = await (
            from det in _context.TrxInvoiceDetails.AsNoTracking()
            join aud in _context.trx_audits.AsNoTracking()
                on det.TrxAuditId equals aud.id
            join sp in _context.spbus.AsNoTracking()
                on aud.spbu_id equals sp.id
            where det.TrxInvoiceId == id
            orderby aud.audit_execution_time ascending,
                    aud.audit_schedule_date ascending,
                    det.CreatedDate ascending
            select new
            {
                TrxInvoiceDetailId = det.Id,
                TrxAuditId = det.TrxAuditId,
                AuditDate = aud.audit_execution_time
                    ?? (
                        aud.audit_schedule_date.HasValue
                            ? aud.audit_schedule_date.Value.ToDateTime(TimeOnly.MinValue)
                            : aud.created_date
                    ),
                Description = "Audit SPBU " + sp.spbu_no + (sp.address != null && sp.address != "" ? ", " + sp.address : ""),
                IsDeleted = det.IsDeleted,
                AuditFee = det.AuditFee,
                LumpsumFee = det.LumpsumFee,
                DistanceKm = aud.km_range,
                DistanceSource = aud.invoice_distance_source
            }
        ).ToListAsync();

        // When legacy lines have NULL lumpsum, only one auto-lumpsum per calendar date
        // *within this invoice*. Existing explicit finance adjustments remain untouched.
        var autoLumpsumDays = rawDetails
            .Where(x => !x.IsDeleted && (x.LumpsumFee ?? 0m) > 0m)
            .Select(x => DateOnly.FromDateTime(x.AuditDate))
            .ToHashSet();
        var details = rawDetails.OrderBy(x => x.AuditDate.Date).ThenBy(x => x.TrxAuditId, StringComparer.Ordinal).Select(x =>
        {
            var distanceKm = x.DistanceKm;
            var day = DateOnly.FromDateTime(x.AuditDate);
            var lumpsum = x.IsDeleted ? 0m : x.LumpsumFee ??
                (GetLumpsumFeeByDistance(distanceKm) > 0m && autoLumpsumDays.Add(day)
                    ? 400000m : 0m);

            return new InvoiceDetailItemVM
            {
                TrxInvoiceDetailId = x.TrxInvoiceDetailId,
                TrxAuditId = x.TrxAuditId,
                Date = DateTime.SpecifyKind(x.AuditDate, DateTimeKind.Utc),
                Description = x.Description,
                DistanceKm = distanceKm,
                DistanceSource = x.DistanceSource ?? (distanceKm > 0m ? "LEGACY" : "MISSING"),
                LumpsumEligible = distanceKm > 80m,
                IsDeleted = x.IsDeleted,
                ClaimAmount = 0,
                AuditFee = x.IsDeleted ? 0m : x.AuditFee,
                Lumpsum = lumpsum,
                Amount = (x.IsDeleted ? 0m : x.AuditFee) + lumpsum
            };
        }).OrderBy(x => x.Date).ThenBy(x => x.TrxAuditId).ToList();

        var totalKmRange = details.Where(x => !x.IsDeleted).Sum(x => x.DistanceKm);
        var totalAuditFee = details.Sum(x => x.AuditFee);
        var totalLumpsum = details.Sum(x => x.Lumpsum);
        var totalExpense = claimExpenseAmount + totalAuditFee + totalLumpsum;

        var attachments = await _context.TrxClaimMedias
            .AsNoTracking()
            .Where(x => x.trx_claim_id == claim.id && x.status == "ACTIVE")
            .ToListAsync();

        var attachmentGroups = attachments
            .Where(x => !string.IsNullOrWhiteSpace(x.claim_item_type))
            .GroupBy(x => GetClaimExpenseCategory(x.claim_item_type), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var approvalHistory = await _context.TrxInvoiceApprovals.AsNoTracking()
            .Where(x => x.TrxInvoiceId == invoice.Id)
            .OrderByDescending(x => x.ApprovedDate).ThenByDescending(x => x.Id)
            .ToListAsync();
        var latestApproval = approvalHistory.FirstOrDefault(x => x.TrxClaimId == claim.id);

        var approvalSteps = await (
            from flow in _context.TrxInvoiceApprovalFlows.AsNoTracking()
            join user in _context.app_users.AsNoTracking()
                on flow.ApproverUserId equals user.id
            where flow.TrxInvoiceId == invoice.Id
            orderby flow.ApprovalLevel
            select new InvoiceApprovalStepVM
            {
                Id = flow.Id,
                ApprovalLevel = flow.ApprovalLevel,
                ApproverUserId = flow.ApproverUserId,
                ApproverUsername = user.username,
                ApproverName = user.name,
                Status = flow.Status,
                ActionBy = flow.ActionBy,
                ActionDate = flow.ActionDate,
                RejectionReason = flow.RejectionReason,
                SignaturePath = flow.SignaturePath ?? user.signature_path
            }
        ).ToListAsync();

        var approvalUserOptions = await _context.app_users
            .AsNoTracking()
            .Where(x =>
                x.status == "ACTIVE" &&
                FixedApprovalUsernames.Contains(x.username))
            .OrderBy(x => x.username)
            .Select(x => new InvoiceApprovalUserOptionVM
            {
                Id = x.id,
                Username = x.username,
                Name = x.name
            })
            .ToListAsync();

        // Backward ViewModel compatibility only; no role selection/filtering.
        var approvalLevel1UserOptions = approvalUserOptions
            .Where(x => string.Equals(x.Username, FixedApprovalUsernames[0], StringComparison.OrdinalIgnoreCase))
            .ToList();

        var approvalLevel2UserOptions = approvalUserOptions
            .Where(x => string.Equals(x.Username, FixedApprovalUsernames[1], StringComparison.OrdinalIgnoreCase))
            .ToList();

        var currentPendingApproval = approvalSteps
            .FirstOrDefault(x => x.Status == ApprovalFlowPending);

        var currentAppUserId = await GetCurrentAppUserIdAsync();

        var financePending = claim.status == ClaimUnderReview && invoice.Status == InvoiceInProgress
            && approvalSteps.Count > 0 && approvalSteps.All(x => x.Status == ApprovalFlowPending && x.ActionDate == null)
            && await IsFinanceDecisionPendingAsync(id, claim.id);
        var canFinanceEdit = financePending && claim.status == ClaimUnderReview && await HasRoleAsync("Finance");
        var canCurrentUserApprove = !financePending && invoice.Status == InvoiceInProgress &&
            (claim.status == ClaimUnderReview || claim.status == ClaimPendingApproval) &&
            currentPendingApproval != null &&
            !string.IsNullOrWhiteSpace(currentAppUserId) &&
            string.Equals(
                currentPendingApproval.ApproverUserId,
                currentAppUserId,
                StringComparison.OrdinalIgnoreCase);

        var requestorUser = await GetRequestorUser(invoice.AppUserId, claim.app_user_id);

        var claimExpenses = claimExpenseDetails
            .Select(x => new InvoiceClaimExpenseVM
            {
                Id = x.id,
                Date = x.expense_date ?? DateOnly.FromDateTime(x.created_date),
                Type = x.claim_item_type ?? "",
                Description = x.description ?? x.claim_item_type ?? "Biaya lainnya",
                Amount = x.amount,
                EvidencePath = attachments
                    .Where(m => GetClaimExpenseCategory(m.claim_item_type) == GetClaimExpenseCategory(x.claim_item_type))
                    .Select(m => m.media_path)
                    .FirstOrDefault()
            })
            .OrderBy(x => x.Date)
            .ThenBy(x => x.Type)
            .ToList();

        var printLines = details.Where(x => !x.IsDeleted).Select(x => new InvoicePrintLineVM
        {
            Date = x.Date,
            Description = x.Description,
            AuditFee = x.AuditFee,
            Lumpsum = 0m
        }).Concat(details.Where(x => !x.IsDeleted && x.Lumpsum > 0m).Select(x => new InvoicePrintLineVM
        {
            Date = x.Date.Date,
            Description = "Lumsum",
            Lumpsum = x.Lumpsum
        })).Concat(claimExpenses.Select(x =>
        {
            var category = GetClaimExpenseCategory(
                string.IsNullOrWhiteSpace(x.Type) ? x.Description : x.Type);
            return new InvoicePrintLineVM
            {
                Date = x.Date.ToDateTime(TimeOnly.MinValue),
                Description = x.Description,
                BpjsKesehatan = category == "BPJS_KESEHATAN" ? x.Amount : 0m,
                BpjsKetenagakerjaan = category == "BPJS_KETENAGAKERJAAN" ? x.Amount : 0m,
                VehicleMaintenance = category == "VEHICLE_MAINTENANCE" ? x.Amount : 0m,
                Internet = category == "INTERNET" ? x.Amount : 0m,
                Other = category == "OTHER" ? x.Amount : 0m
            };
        })).OrderBy(x => x.Date.Date)
            .ThenBy(x => x.AuditFee != 0m ? 0 : x.Lumpsum != 0m ? 1 : 2)
            .ThenBy(x => x.Date).ThenBy(x => x.Description, StringComparer.Ordinal).ToList();

        var vm = new InvoiceDetailViewModel
        {
            Id = invoice.Id,
            InvoiceNo = invoice.InvoiceNo,
            Status = invoice.Status,
            ClaimDate = claim.claim_date,

            EmployeeName = requestorUser.Name,
            RequestorSignaturePath = requestorUser.SignaturePath,

            Period = $"{invoice.InvoicePeriodStart:dd MMM yyyy} - {invoice.InvoicePeriodEnd:dd MMM yyyy}",
            Homebase = requestorUser.Homebase,
            AuditorCode = requestorUser.AuditorCode,
            ClaimExpenses = claimExpenses,
            ExpenseWarnings = GetExpenseWarnings(claimExpenseDetails.Select(x => (x.claim_item_type, x.description, x.amount, x.expense_date)).ToList()),
            CanFinanceEdit = canFinanceEdit,
            FinanceDecisionPending = financePending,
            PrintLines = printLines,
            TotalKmRange = totalKmRange,
            Job = "Audit SPBU",

            Items = details,

            ClaimExpenseAmount = claimExpenseAmount,
            TotalExpense = totalExpense,
            TotalAuditFee = totalAuditFee,
            TotalLumpsum = totalLumpsum,

            LessDirectCharges = 0,
            LessAdvances = 0,

            Attachments = attachments,
            AttachmentGroups = attachmentGroups,

            // Nama bank dan nomor rekening selalu berasal dari app_user pemilik invoice.
            // Jika nomor rekening kosong, jangan tampilkan nama bank/pemilik secara misleading.
            BankName = requestorUser.BankAccountNumber == "-" ? "-" : requestorUser.BankName,
            BankAccount = requestorUser.BankAccountNumber,
            BankOwner = requestorUser.BankAccountNumber == "-" ? "-" : requestorUser.Name,

            ApprovedBy = latestApproval != null
                ? latestApproval.ApprovedBy
                : claim.status == ClaimApproved
                    ? "Finance / Accounting"
                    : null,

            ApprovedDate = latestApproval?.ApprovedDate,
            RejectionReason = latestApproval?.RejectionReason,

            ApprovalSteps = approvalSteps,
            ApprovalHistory = approvalHistory,
            ApprovalUserOptions = approvalUserOptions,
            ApprovalLevel1UserOptions = approvalLevel1UserOptions,
            ApprovalLevel2UserOptions = approvalLevel2UserOptions,
            CanCurrentUserApprove = canCurrentUserApprove,
            CurrentApprovalLevel = currentPendingApproval?.ApprovalLevel,
            CurrentApproverName = currentPendingApproval == null
                ? null
                : string.IsNullOrWhiteSpace(currentPendingApproval.ApproverName)
                    ? currentPendingApproval.ApproverUsername
                    : currentPendingApproval.ApproverName
        };

        if (setViewBag)
        {
            ViewBag.ClaimExpenseAmounts = claimExpenseAmounts;
            ViewBag.InvoiceStatus = invoice.Status;
            ViewBag.InvoiceStatusLabel = GetInvoiceStatusLabel(invoice.Status);
            ViewBag.ClaimStatus = claim.status;
            ViewBag.ClaimStatusLabel = GetClaimStatusLabel(claim.status);
        }

        return vm;
    }

    private static decimal GetLumpsumFeeByDistance(decimal kmRange)
    {
        return kmRange > 80 ? 400000m : 0m;
    }

    private static string GetClaimExpenseCategory(string description)
    {
        var value = (description ?? "").Trim().ToUpperInvariant();

        if (value.Contains("BPJS") &&
            (value.Contains("KESEHATAN") || value.Contains("BPJS KES") || value.Contains("BPJS_KES")))
            return "BPJS_KESEHATAN";

        if (value.Contains("BPJS") &&
            (value.Contains("KETENAGAKERJAAN") || value.Contains("TK")))
            return "BPJS_KETENAGAKERJAAN";

        if (value.Contains("VEHICLE") ||
            value.Contains("MAINTENANCE") ||
            value.Contains("KENDARAAN") ||
            value.Contains("SERVICE") ||
            value.Contains("SERVIS"))
            return "VEHICLE_MAINTENANCE";

        if (value.Contains("INTERNET") || value.Contains("KUOTA") || value.Contains("PULSA") || value.Contains("DATA"))
            return "INTERNET";

        return "OTHER";
    }

    private async Task SeedInvoiceFeesFromAuditsAsync(List<TrxInvoiceDetail> details)
    {
        var auditIds = details.Select(x => x.TrxAuditId).ToList();
        var auditData = await _context.trx_audits.AsNoTracking()
            .Where(x => auditIds.Contains(x.id))
            .Select(x => new
            {
                x.id,
                x.audit_execution_time,
                x.audit_schedule_date,
                x.created_date,
                x.km_range
            }).ToListAsync();
        var auditsById = auditData.ToDictionary(x => x.id);

        // One invoice can have multiple audited SPBU on the same day.
        // Existing explicit finance values are honored; NULL means legacy unset.
        var grouped = details.Where(x => auditsById.ContainsKey(x.TrxAuditId))
            .GroupBy(x =>
            {
                var a = auditsById[x.TrxAuditId];
                return DateOnly.FromDateTime(a.audit_execution_time ??
                    (a.audit_schedule_date.HasValue
                        ? a.audit_schedule_date.Value.ToDateTime(TimeOnly.MinValue)
                        : a.created_date));
            });
        foreach (var day in grouped)
        {
            var daily = day.Where(x => !x.IsDeleted).OrderBy(x => x.TrxAuditId, StringComparer.Ordinal).ToList();
            // Do not reseed zero fees here: Finance may explicitly reduce an audit fee to zero.
            // Imported invoice details already receive the default audit fee at creation.

            var hasLumpsum = daily.Any(x => (x.LumpsumFee ?? 0m) > 0m);
            if (!hasLumpsum)
            {
                var firstEligible = daily.FirstOrDefault(x =>
                    auditsById[x.TrxAuditId].km_range > 80m && !x.LumpsumFee.HasValue);
                if (firstEligible != null)
                    firstEligible.LumpsumFee = 400000m;
            }
            foreach (var d in daily)
                if (!d.LumpsumFee.HasValue) d.LumpsumFee = 0m;
        }
    }

    private async Task<bool> HasRoleAsync(params string[] roles)
    {
        var username = GetCurrentUser();
        var userRoles = await (
            from user in _context.app_users.AsNoTracking()
            join assignment in _context.app_user_roles.AsNoTracking() on user.id equals assignment.app_user_id
            join role in _context.app_roles.AsNoTracking() on assignment.app_role_id equals role.id
            where user.username == username && user.status == "ACTIVE" && role.status == "ACTIVE"
            select role.name
        ).ToListAsync();
        return userRoles.Any(name => roles.Any(r =>
            string.Equals(r, name?.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    private Task<bool> HasFinanceReportingRoleAsync() =>
        HasRoleAsync("Finance", "Report", "Legacy", "Admin");

    // One warning per violated rule; never stop after the first category.
    private static List<string> GetExpenseWarnings(
        List<(string claim_item_type, string? description, decimal amount, DateOnly? expense_date)> expenses)
    {
        var warnings = new List<string>();
        var maxima = new Dictionary<string, decimal>
        {
            ["BPJS_KETENAGAKERJAAN"] = 36800m,
            ["BPJS_KESEHATAN"] = 35000m,
            ["VEHICLE_MAINTENANCE"] = 35000m,
            ["INTERNET"] = 100000m
        };
        foreach (var item in expenses)
        {
            var category = GetClaimExpenseCategory(
                string.IsNullOrWhiteSpace(item.claim_item_type) ? item.description ?? "" : item.claim_item_type);
            if (maxima.TryGetValue(category, out var limit) && item.amount > limit)
                warnings.Add($"{item.claim_item_type} Rp{item.amount:N0} melebihi batas Rp{limit:N0}.");
            if (item.amount < 0m)
                warnings.Add($"{item.claim_item_type}: nominal tidak boleh negatif.");
            if ((category == "VEHICLE_MAINTENANCE" || category == "INTERNET" || category == "OTHER")
                && !item.expense_date.HasValue)
                warnings.Add($"{item.claim_item_type}: tanggal pengeluaran wajib diisi.");
        }
        return warnings;
    }

    private async Task<string?> ValidateExpenseClaimsAsync(string claimId)
    {
        var expenses = await _context.TrxClaimDetails.AsNoTracking()
            .Where(x => x.trx_claim_id == claimId)
            .Select(x => new { x.claim_item_type, x.description, x.amount, x.expense_date }).ToListAsync();
        var warnings = GetExpenseWarnings(expenses
            .Select(x => (x.claim_item_type, x.description, x.amount, x.expense_date)).ToList());
        var media = await _context.TrxClaimMedias.AsNoTracking()
            .Where(x => x.trx_claim_id == claimId && x.status == "ACTIVE")
            .Select(x => new { x.claim_item_type, x.media_path }).ToListAsync();
        foreach (var item in expenses.Where(x => x.amount > 0))
        {
            var category = GetClaimExpenseCategory(item.claim_item_type);
            if (!media.Any(x => GetClaimExpenseCategory(x.claim_item_type) == category
                && !string.IsNullOrWhiteSpace(x.media_path)))
                warnings.Add($"Evidence {category.Replace('_', ' ')} belum tersedia.");
        }
        return warnings.Count == 0 ? null : string.Join(" | ", warnings.Distinct());
    }

    private static string ResolveInvoiceId(string id, InvoiceApprovalPostVM model)
    {
        if (!string.IsNullOrWhiteSpace(model?.Id))
            return model.Id;

        return id;
    }

    private void ApplyFinanceAdjustment(
        List<TrxInvoiceDetail> invoiceDetails,
        List<InvoiceApprovalDetailPostVM> postedItems)
    {
        if (postedItems == null || !postedItems.Any())
            return;

        var postedMap = postedItems
            .Where(x => !string.IsNullOrWhiteSpace(x.TrxInvoiceDetailId))
            .GroupBy(x => x.TrxInvoiceDetailId)
            .ToDictionary(x => x.Key, x => x.First());

        foreach (var detail in invoiceDetails)
        {
            if (!postedMap.TryGetValue(detail.Id, out var posted))
                continue;

            if (posted.IsDeleted)
            {
                detail.AuditFee = 0;
                detail.LumpsumFee = 0;
                continue;
            }

            detail.AuditFee = posted.AuditFee < 0 ? 0 : posted.AuditFee;
            detail.LumpsumFee = posted.LumpsumFee < 0 ? 0 : posted.LumpsumFee;
        }
    }

    private async Task<TrxInvoiceApproval> BuildApprovalSnapshot(
        TrxInvoice invoice,
        trx_claim claim,
        List<TrxInvoiceDetail> invoiceDetails,
        string action,
        string rejectionReason)
    {
        var claimExpenseAmount = await _context.TrxClaimDetails
            .Where(x => x.trx_claim_id == claim.id)
            .SumAsync(x => (decimal?)x.amount) ?? 0;

        var totalAuditFee = invoiceDetails.Where(x => !x.IsDeleted).Sum(x => x.AuditFee);
        var totalLumpsumFee = invoiceDetails.Where(x => !x.IsDeleted).Sum(x => x.LumpsumFee ?? 0);
        var totalExpense = claimExpenseAmount + totalAuditFee + totalLumpsumFee;

        var currentUser = GetCurrentUser();
        var now = DateTime.Now;

        return new TrxInvoiceApproval
        {
            Id = Guid.NewGuid().ToString(),
            TrxInvoiceId = invoice.Id,
            TrxClaimId = claim.id,
            ApprovalAction = action,
            ClaimExpenseAmount = claimExpenseAmount,
            TotalAuditFee = totalAuditFee,
            TotalLumpsumFee = totalLumpsumFee,
            TotalExpense = totalExpense,
            RejectionReason = rejectionReason,
            ApprovedBy = currentUser,
            ApprovedDate = now,
            CreatedBy = currentUser,
            CreatedDate = now,
            TrxInvoiceApprovalDetails = invoiceDetails.Select(x => new TrxInvoiceApprovalDetail
            {
                Id = Guid.NewGuid().ToString(),
                TrxInvoiceDetailId = x.Id,
                TrxAuditId = x.TrxAuditId,
                AuditFee = x.IsDeleted ? 0m : x.AuditFee,
                LumpsumFee = x.IsDeleted ? 0m : x.LumpsumFee ?? 0,
                LineTotal = x.IsDeleted ? 0m : x.AuditFee + (x.LumpsumFee ?? 0),
                CreatedBy = currentUser,
                CreatedDate = now
            }).ToList()
        };
    }

    private async Task EnsureFixedApprovalFlowAsync(string invoiceId)
    {
        var users = await _context.app_users
            .AsNoTracking()
            .Where(x =>
                x.status == "ACTIVE" &&
                FixedApprovalUsernames.Contains(x.username))
            .Select(x => new { x.id, x.username })
            .ToListAsync();

        var userByUsername = users.ToDictionary(
            x => x.username,
            StringComparer.OrdinalIgnoreCase);

        var missing = FixedApprovalUsernames
            .Where(username => !userByUsername.ContainsKey(username))
            .ToList();

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Approval user ACTIVE tidak ditemukan: " + string.Join(", ", missing));
        }

        var requiredUserIds = FixedApprovalUsernames
            .Select(username => userByUsername[username].id)
            .ToList();

        var existingFlows = await _context.TrxInvoiceApprovalFlows
            .Where(x => x.TrxInvoiceId == invoiceId)
            .OrderBy(x => x.ApprovalLevel)
            .ToListAsync();

        var matches = existingFlows.Count == requiredUserIds.Count &&
                      existingFlows.Select(x => x.ApproverUserId)
                          .SequenceEqual(requiredUserIds, StringComparer.OrdinalIgnoreCase);

        if (matches)
            return;

        if (existingFlows.Any(x => x.Status != ApprovalFlowPending))
        {
            throw new InvalidOperationException(
                "Approval flow invoice sudah memiliki action dan tidak dapat diganti otomatis.");
        }

        if (existingFlows.Count > 0)
            _context.TrxInvoiceApprovalFlows.RemoveRange(existingFlows);

        var currentUser = GetCurrentUser();
        var now = DateTime.Now;

        for (var i = 0; i < requiredUserIds.Count; i++)
        {
            _context.TrxInvoiceApprovalFlows.Add(new TrxInvoiceApprovalFlow
            {
                Id = Guid.NewGuid().ToString(),
                TrxInvoiceId = invoiceId,
                ApprovalLevel = i + 1,
                ApproverUserId = requiredUserIds[i],
                Status = ApprovalFlowPending,
                CreatedBy = currentUser,
                CreatedDate = now,
                UpdatedBy = currentUser,
                UpdatedDate = now
            });
        }

        NormalizeDateTimesForPostgres();
        await _context.SaveChangesAsync();
    }

    private async Task<string?> GetCurrentAppUserIdAsync()
    {
        var username = GetCurrentUser();

        return await _context.app_users
            .AsNoTracking()
            .Where(x => x.username == username)
            .Select(x => x.id)
            .FirstOrDefaultAsync();
    }

    private string GetCurrentUser()
    {
        return User.Identity?.Name ?? "SYSTEM";
    }

    private void NormalizeDateTimesForPostgres()
    {
        foreach (var entry in _context.ChangeTracker.Entries())
        {
            if (entry.State != EntityState.Added && entry.State != EntityState.Modified)
                continue;

            foreach (var property in entry.Properties)
            {
                var clrType = Nullable.GetUnderlyingType(property.Metadata.ClrType)
                              ?? property.Metadata.ClrType;

                if (clrType != typeof(DateTime))
                    continue;

                if (property.CurrentValue == null)
                    continue;

                var dateValue = (DateTime)property.CurrentValue;
                var columnType = property.Metadata.GetColumnType()?.ToLowerInvariant() ?? "";

                if (columnType.Contains("timestamp with time zone") ||
                    columnType.Contains("timestamptz"))
                {
                    if (dateValue.Kind == DateTimeKind.Utc)
                    {
                        property.CurrentValue = dateValue;
                    }
                    else if (dateValue.Kind == DateTimeKind.Local)
                    {
                        property.CurrentValue = dateValue.ToUniversalTime();
                    }
                    else
                    {
                        property.CurrentValue = DateTime.SpecifyKind(dateValue, DateTimeKind.Local).ToUniversalTime();
                    }
                }
                else if (columnType.Contains("timestamp without time zone") ||
                         columnType.Contains("timestamp"))
                {
                    property.CurrentValue = DateTime.SpecifyKind(dateValue, DateTimeKind.Unspecified);
                }
            }
        }
    }

    private async Task<string?> GetUserSignaturePathAsync(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        return await _context.app_users
            .AsNoTracking()
            .Where(x => x.id == userId)
            .Select(x => x.signature_path)
            .FirstOrDefaultAsync();
    }

    private async Task<(string Name, string SignaturePath, string Homebase, string AuditorCode, string BankName, string BankAccountNumber)> GetRequestorUser(
        string invoiceAppUserId,
        string claimAppUserId)
    {
        var userId = !string.IsNullOrWhiteSpace(invoiceAppUserId)
            ? invoiceAppUserId
            : claimAppUserId;

        if (string.IsNullOrWhiteSpace(userId))
            return ("-", "", "-", "-", "-", "-");

        var user = await _context.app_users
            .AsNoTracking()
            .Where(x => x.id == userId)
            .Select(x => new
            {
                x.name,
                x.signature_path,
                x.homebase,
                x.auditor_code,
                x.bank_name,
                x.bank_account_number
            })
            .FirstOrDefaultAsync();

        if (user == null)
            return ("-", "", "-", "-", "-", "-");

        return (
            string.IsNullOrWhiteSpace(user.name) ? "-" : user.name,
            user.signature_path ?? "",
            string.IsNullOrWhiteSpace(user.homebase) ? "-" : user.homebase,
            string.IsNullOrWhiteSpace(user.auditor_code) ? "-" : user.auditor_code,
            string.IsNullOrWhiteSpace(user.bank_name) ? "-" : user.bank_name.Trim(),
            string.IsNullOrWhiteSpace(user.bank_account_number) ? "-" : user.bank_account_number.Trim()
        );
    }

    private static string SanitizeFileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Guid.NewGuid().ToString("N");

        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(value.Select(ch => invalid.Contains(ch) ? '-' : ch).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? Guid.NewGuid().ToString("N") : clean;
    }
}
public class InvoiceAuditorOptionVM
{
    public string Id { get; set; }
    public string Name { get; set; }
}
