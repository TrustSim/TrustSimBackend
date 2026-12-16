namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Đại diện cho một tác vụ nạp tài liệu RAG chạy nền trên Worker.
/// </summary>
public sealed record DocumentIngestionJob(
    Guid DocumentId,
    string? TempFilePath = null,
    string? OriginalFileName = null);

/// <summary>
/// Hàng đợi bất đồng bộ điều phối tác vụ RAG Ingestion để giới hạn đồng thời, tiết kiệm RAM và tránh mất job.
/// </summary>
public interface IDocumentIngestionQueue
{
    bool HasActiveWorker { get; set; }
    bool TryEnqueueUrl(Guid documentId);
    bool TryEnqueueTempFile(Guid documentId, string tempFilePath, string originalFileName);
    bool IsQueuedOrProcessing(Guid documentId);
    ValueTask<DocumentIngestionJob> DequeueAsync(CancellationToken cancellationToken);
    void MarkCompleted(Guid documentId);
}
