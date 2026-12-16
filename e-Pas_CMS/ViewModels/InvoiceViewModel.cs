using e_Pas_CMS.Models;

namespace e_Pas_CMS.ViewModels
{
    public class InvoiceVM
    {
        public string Id { get; set; } = null!;

        public string InvoiceNo { get; set; } = null!;

        public DateTime? InvoiceDate { get; set; }

        public string? EmployeeId { get; set; }

        public DateTime? ExpectedDate { get; set; }

        public decimal TotalAmount { get; set; }

        public string Status { get; set; } = null!;

        public string SurveyorName { get; set; } = "-";

        public DateTime? ClaimSubmittedDate { get; set; }
    }

    public class InvoiceDetailVM
    {
        public string AuditId { get; set; } = null!;

        public string? ReportNo { get; set; }

        public decimal Amount { get; set; }

        public string Status { get; set; } = null!;

    }

    public class InvoiceDetailPageVM
    {
        public TrxInvoice Invoice { get; set; } = null!;

        public List<InvoiceDetailVM> Details { get; set; } = new List<InvoiceDetailVM>();
    }

    public class InvoiceDetailViewModel
    {
        // =========================
        // BASIC INFO
        // =========================
        public string Id { get; set; } = null!;

        public string InvoiceNo { get; set; } = null!;
        public string RequestorSignaturePath { get; set; }

        public decimal TotalKmRange { get; set; }

        public string Status { get; set; } = null!;

        public DateTime ClaimDate { get; set; }

        // =========================
        // HEADER INFO
        // =========================
        public string EmployeeName { get; set; } = "-";

        public string Period { get; set; } = "-";

        public string Homebase { get; set; } = "-";

        public string AuditorCode { get; set; } = "-";

        public List<InvoiceClaimExpenseVM> ClaimExpenses { get; set; } = new();

        public List<string> ExpenseWarnings { get; set; } = new();
        public bool CanFinanceEdit { get; set; }
        public bool FinanceDecisionPending { get; set; }
        public List<TrxInvoiceApproval> ApprovalHistory { get; set; } = new();

        public List<InvoicePrintLineVM> PrintLines { get; set; } = new();

        public string Job { get; set; } = "Audit SPBU";

        // =========================
        // DETAIL ITEMS
        // =========================
        public List<InvoiceDetailItemVM> Items { get; set; } = new List<InvoiceDetailItemVM>();

        // =========================
        // TOTALS
        // ClaimExpenseAmount = SUM(trx_claim_detail.amount)
        // TotalAuditFee      = SUM(trx_invoice_detail.audit_fee)
        // TotalLumpsum       = SUM(trx_invoice_detail.lumpsum_fee)
        // TotalExpense       = ClaimExpenseAmount + TotalAuditFee + TotalLumpsum
        // =========================
        public decimal ClaimExpenseAmount { get; set; }

        public decimal TotalExpense { get; set; }

        public decimal TotalAuditFee { get; set; }

        public decimal TotalLumpsum { get; set; }

        // =========================
        // SUMMARY EXTRA
        // =========================
        public decimal LessDirectCharges { get; set; }

        public decimal LessAdvances { get; set; }

        public decimal AmountDue =>
            TotalExpense - LessDirectCharges - LessAdvances;

        // =========================
        // ATTACHMENTS
        // =========================
        public List<trx_claim_media> Attachments { get; set; } = new List<trx_claim_media>();

        public Dictionary<string, trx_claim_media> AttachmentGroups { get; set; } = new Dictionary<string, trx_claim_media>();

        // =========================
        // BANK INFO
        // =========================
        public string BankName { get; set; } = "";

        public string BankAccount { get; set; } = "";

        public string BankOwner { get; set; } = "";

        // =========================
        // APPROVAL FINANCE
        // =========================
        public string? ApprovedBy { get; set; }

        public DateTime? ApprovedDate { get; set; }

        public string? RejectionReason { get; set; }

        // =========================
        // MULTI APPROVAL
        // =========================
        public List<InvoiceApprovalStepVM> ApprovalSteps { get; set; } = new();

        // Semua user aktif: hanya dipakai untuk Level 3 dan seterusnya.
        public List<InvoiceApprovalUserOptionVM> ApprovalUserOptions { get; set; } = new();

        // Level 1 wajib: kandidat hanya user aktif dengan role Finance.
        public List<InvoiceApprovalUserOptionVM> ApprovalLevel1UserOptions { get; set; } = new();

        // Level 2 wajib: kandidat hanya user aktif role Audit Report pada app Legacy
        // (juga menerima label role "Audit Report, Legacy" untuk compatibility).
        public List<InvoiceApprovalUserOptionVM> ApprovalLevel2UserOptions { get; set; } = new();

        public bool HasApprovalFlow => ApprovalSteps.Count > 0;

        public bool CanCurrentUserApprove { get; set; }

        public int? CurrentApprovalLevel { get; set; }

        public string? CurrentApproverName { get; set; }

        // Backward compatibility kalau view lama masih pakai RejectReason
        public string? RejectReason
        {
            get => RejectionReason;
            set => RejectionReason = value;
        }

        // =========================
        // HELPER DISPLAY
        // =========================
        public string StatusLabel =>
            Status switch
            {
                "NOT_CLAIMED" => "Menunggu Aksi",
                "IN_PROGRESS" => "Sedang Diproses",
                "COMPLETED" => "Selesai",
                "REJECTED" => "Ditolak",

                "IN_PROGRESS_SUBMIT" => "Submit Diproses",
                "UNDER_REVIEW" => "Sedang Direview",
                "PENDING_APPROVAL" => "Menunggu Persetujuan",
                "APPROVED" => "Disetujui",

                "PROCESS" => "Sedang Diproses",
                "REVIEW" => "Menunggu Persetujuan",

                _ => Status ?? "-"
            };
    }

    public class InvoiceDetailItemVM
    {
        public string TrxInvoiceDetailId { get; set; } = null!;

        public string TrxAuditId { get; set; } = null!;

        public DateTime Date { get; set; }

        public string? Description { get; set; }

        // ClaimAmount hanya diisi di row pertama untuk display claim expense
        public decimal ClaimAmount { get; set; }

        // Amount = line total display.
        // Row pertama: claim amount + audit fee + lumpsum.
        // Row lain: audit fee + lumpsum.
        public decimal Amount { get; set; }

        public decimal AuditFee { get; set; }

        public decimal Lumpsum { get; set; }

        public decimal DistanceKm { get; set; }
        public string DistanceSource { get; set; } = "MISSING";
        public bool LumpsumEligible { get; set; }
        public bool IsDeleted { get; set; }
    }

    public class InvoiceApprovalUserOptionVM
    {
        public string Id { get; set; } = null!;
        public string Username { get; set; } = null!;
        public string Name { get; set; } = null!;

        public string DisplayName =>
            string.IsNullOrWhiteSpace(Name)
                ? Username
                : $"{Name} ({Username})";
    }

    public class InvoiceApprovalStepVM
    {
        public string Id { get; set; } = null!;
        public int ApprovalLevel { get; set; }
        public string ApproverUserId { get; set; } = null!;
        public string ApproverUsername { get; set; } = "-";
        public string ApproverName { get; set; } = "-";
        public string Status { get; set; } = "PENDING";
        public string? ActionBy { get; set; }
        public DateTime? ActionDate { get; set; }
        public string? RejectionReason { get; set; }
        public string? SignaturePath { get; set; }
    }

    public class InvoiceStartProcessVM
    {
        public string Id { get; set; } = null!;
        public List<string> ApproverUserIds { get; set; } = new();

        // Saat claim masih UNDER_REVIEW, Finance boleh menyesuaikan
        // Audit Fee dan Lumpsum sebelum invoice masuk approval flow.
        public List<InvoiceApprovalDetailPostVM> Items { get; set; } = new();
    }

    public class InvoiceApprovalPostVM
    {
        public string Id { get; set; } = null!;

        public string? RejectionReason { get; set; }

        public List<InvoiceApprovalDetailPostVM> Items { get; set; } = new List<InvoiceApprovalDetailPostVM>();
    }

    public class InvoiceApprovalDetailPostVM
    {
        public string TrxInvoiceDetailId { get; set; }
        public decimal AuditFee { get; set; }
        public decimal LumpsumFee { get; set; }
        public bool IsDeleted { get; set; }
    }


}
namespace e_Pas_CMS.ViewModels
{
    public class InvoiceClaimExpenseVM
    {
        public string Id { get; set; } = "";
        public DateOnly Date { get; set; }
        public string Type { get; set; } = "";
        public string Description { get; set; } = "";
        public decimal Amount { get; set; }
        public string? EvidencePath { get; set; }
    }

    public class InvoicePrintLineVM
    {
        public DateTime Date { get; set; }
        public string Description { get; set; } = "";
        public decimal AuditFee { get; set; }
        public decimal Lumpsum { get; set; }
        public decimal BpjsKesehatan { get; set; }
        public decimal BpjsKetenagakerjaan { get; set; }
        public decimal VehicleMaintenance { get; set; }
        public decimal Internet { get; set; }
        public decimal Other { get; set; }
        public decimal Total => AuditFee + Lumpsum + BpjsKesehatan + BpjsKetenagakerjaan
            + VehicleMaintenance + Internet + Other;
    }

    public class InvoiceMonthlySummaryVM
    {
        public string Period { get; set; } = "";
        public DateTime Start { get; set; }
        public DateTime EndExclusive { get; set; }
        public List<InvoiceMonthlySummaryLineVM> Items { get; set; } = new();
        public decimal Total => Items.Sum(x => x.TotalAmount);
    }

    public class InvoiceMonthlySummaryLineVM
    {
        public string InvoiceId { get; set; } = "";
        public string InvoiceNo { get; set; } = "";
        public string AuditorName { get; set; } = "";
        public string AuditorCode { get; set; } = "";
        public string Homebase { get; set; } = "";
        public DateTime? AuditStart { get; set; }
        public DateTime? AuditEnd { get; set; }
        public decimal AuditFee { get; set; }
        public decimal Lumpsum { get; set; }
        public decimal Transport { get; set; }
        public decimal BpjsKesehatan { get; set; }
        public decimal BpjsKetenagakerjaan { get; set; }
        public decimal Vehicle { get; set; }
        public decimal Internet { get; set; }
        public decimal FreidDocument { get; set; }
        public decimal Bagasi { get; set; }
        public decimal Hotel { get; set; }
        public decimal Others { get; set; }
        public decimal TotalAmount => AuditFee + Lumpsum + Transport + BpjsKesehatan
            + BpjsKetenagakerjaan + Vehicle + Internet + FreidDocument + Bagasi + Hotel + Others;
    }
}