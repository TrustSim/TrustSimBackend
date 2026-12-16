using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.System.DTOs.Responses;

public class DocumentDto
{
    public Guid Id { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    public string LinkUrl { get; set; } = string.Empty;
    public DocumentType DocumentType { get; set; } = DocumentType.GENERAL;
    public DocumentStatus Status { get; set; } = DocumentStatus.PENDING;
    public int TotalChunks { get; set; }
    public int TotalTokens { get; set; }
    public DateTime? CrawledAt { get; set; }
    public string? ErrorMessage { get; set; }

    // Audit Info
    public bool IsActive { get; set; } = true;
    public DateTime CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime UpdatedDate { get; set; }
    public string? UpdatedBy { get; set; }

    /// <summary>
    /// Maps a <see cref="Document"/> entity to <see cref="DocumentDto"/>, optionally redacting internal operational fields for public callers.
    /// </summary>
    public static DocumentDto FromEntity(Document doc, bool includeInternalDetails = true)
    {
        var linkUrl = doc.LinkUrl;
        if (!includeInternalDetails && linkUrl.StartsWith("uploaded://", StringComparison.OrdinalIgnoreCase))
        {
            linkUrl = string.Empty;
        }

        return new DocumentDto
        {
            Id = doc.Id,
            DocumentName = doc.DocumentName,
            LinkUrl = linkUrl,
            DocumentType = doc.DocumentType,
            Status = doc.Status,
            TotalChunks = doc.TotalChunks,
            TotalTokens = doc.TotalTokens,
            CrawledAt = doc.CrawledAt,
            ErrorMessage = includeInternalDetails ? doc.ErrorMessage : null,
            IsActive = doc.IsActive,
            CreatedDate = doc.CreatedDate,
            CreatedBy = includeInternalDetails ? doc.CreatedBy : null,
            UpdatedDate = doc.UpdatedDate,
            UpdatedBy = includeInternalDetails ? doc.UpdatedBy : null
        };
    }
}
