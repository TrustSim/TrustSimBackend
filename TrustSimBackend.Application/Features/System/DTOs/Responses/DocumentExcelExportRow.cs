namespace TrustSimBackend.Application.Features.System.DTOs.Responses;

public class DocumentExcelExportRow
{
    public string DocumentName { get; set; } = string.Empty;
    public string DocumentType { get; set; } = string.Empty;
    public string LinkUrl { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int TotalChunks { get; set; }
    public bool IsActive { get; set; }
    public string CreatedDate { get; set; } = string.Empty;
}
