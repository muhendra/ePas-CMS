namespace e_Pas_CMS.ViewModels;

/// <summary>Sanitized, user-facing details of a failed CSV import.</summary>
public sealed class ImportUploadIssue
{
    public int RowNumber { get; set; }
    public string SpbuNo { get; set; } = "-";
    public string AuditDate { get; set; } = "-";
    public string InvoiceNo { get; set; } = "-";
    public string ExistingStatus { get; set; } = "-";
    public string Reason { get; set; } = "-";
}
