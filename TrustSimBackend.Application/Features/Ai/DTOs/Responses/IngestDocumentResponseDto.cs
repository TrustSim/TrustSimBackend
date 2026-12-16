using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.Ai.DTOs.Responses;

public class IngestDocumentResponseDto
{
    public Guid DocumentId { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    public string LinkUrl { get; set; } = string.Empty;
    public DocumentType DocumentType { get; set; }
    public DocumentStatus Status { get; set; }
    public int TotalChunks { get; set; }
    public int TotalTokens { get; set; }
    public DateTime? CrawledAt { get; set; }
    public string? ErrorMessage { get; set; }

    public static IngestDocumentResponseDto FromEntity(Document doc) => new()
    {
        DocumentId = doc.Id,
        DocumentName = doc.DocumentName,
        LinkUrl = doc.LinkUrl,
        DocumentType = doc.DocumentType,
        Status = doc.Status,
        TotalChunks = doc.TotalChunks,
        TotalTokens = doc.TotalTokens,
        CrawledAt = doc.CrawledAt,
        ErrorMessage = doc.ErrorMessage
    };
}
