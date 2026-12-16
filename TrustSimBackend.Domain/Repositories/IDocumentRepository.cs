using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;

namespace TrustSimBackend.Domain.Repositories;

/// <summary>
/// Repository Interface quản lý Văn bản / Điều khoản / Tài liệu RAG (Document).
/// </summary>
public interface IDocumentRepository
{
    Task<IReadOnlyList<Document>> GetAllAsync(bool activeOnly = true, CancellationToken cancellationToken = default);
    Task<(IReadOnlyList<Document> Items, int TotalCount)> GetPagedAsync(DocumentQueryFilter filter, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Document>> GetForExportAsync(DocumentQueryFilter filter, int maxRows = 100000, CancellationToken cancellationToken = default);
    Task<Document?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<Document?> GetByIdWithChunksAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Document>> GetByStatusAsync(DocumentStatus status, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken = default);
    Task AddAsync(Document document, CancellationToken cancellationToken = default);
    void Update(Document document);
    Task<int> HardDeleteAsync(Guid id, CancellationToken cancellationToken = default);
    Task<int> ResetStuckIngestingDocumentsAsync(CancellationToken cancellationToken = default);
}
