using Microsoft.EntityFrameworkCore;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence.Extensions;
using TrustSimBackend.Infrastructure.Persistence.SortMappings;

namespace TrustSimBackend.Infrastructure.Persistence.Repositories;

public class DocumentRepository : IDocumentRepository
{
    private readonly TrustSimDbContext _context;

    public DocumentRepository(TrustSimDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<Document>> GetAllAsync(bool activeOnly = true, CancellationToken cancellationToken = default)
    {
        var query = _context.Documents.AsQueryable();
        if (activeOnly)
        {
            query = query.Where(d => d.IsActive);
        }
        return await query.OrderBy(d => d.DocumentName).ToListAsync(cancellationToken);
    }

    public async Task<(IReadOnlyList<Document> Items, int TotalCount)> GetPagedAsync(
        DocumentQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        var query = BuildFilteredQuery(filter);
        return await query.ToPagedTupleAsync(filter.PageIndex, filter.PageSize, cancellationToken);
    }

    public async Task<IReadOnlyList<Document>> GetForExportAsync(
        DocumentQueryFilter filter,
        int maxRows = 100000,
        CancellationToken cancellationToken = default)
    {
        var limit = maxRows > 0 ? Math.Min(maxRows, 100000) : 100000;
        var query = BuildFilteredQuery(filter);
        return await query.AsNoTracking().Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<Document?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.Documents.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
    }

    public async Task<Document?> GetByIdWithChunksAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.Documents
            .Include(d => d.Chunks.OrderBy(c => c.ChunkIndex))
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<Document>> GetByStatusAsync(DocumentStatus status, CancellationToken cancellationToken = default)
    {
        return await _context.Documents
            .Where(d => d.Status == status)
            .OrderByDescending(d => d.CreatedDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.Documents.AnyAsync(d => d.Id == id, cancellationToken);
    }

    public async Task AddAsync(Document document, CancellationToken cancellationToken = default)
    {
        await _context.Documents.AddAsync(document, cancellationToken);
    }

    public void Update(Document document)
    {
        _context.Documents.Update(document);
    }

    public async Task<int> HardDeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (_context.Database.IsRelational())
        {
            return await _context.Documents
                .Where(d => d.Id == id)
                .ExecuteDeleteAsync(cancellationToken);
        }

        var existing = await _context.Documents.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (existing == null)
        {
            return 0;
        }

        _context.Documents.Remove(existing);
        return await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> ResetStuckIngestingDocumentsAsync(CancellationToken cancellationToken = default)
    {
        const string recoveryMessage = "Tiến trình xử lý tài liệu bị gián đoạn do máy chủ khởi động lại. Vui lòng chạy nạp lại tài liệu.";
        if (_context.Database.IsRelational())
        {
            var utcNow = DateTime.UtcNow;
            return await _context.Documents
                .Where(d => d.Status == DocumentStatus.CRAWLING || d.Status == DocumentStatus.PROCESSING)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.Status, DocumentStatus.FAILED)
                    .SetProperty(d => d.ErrorMessage, recoveryMessage)
                    .SetProperty(d => d.UpdatedDate, utcNow), cancellationToken);
        }

        var stuck = await _context.Documents
            .Where(d => d.Status == DocumentStatus.CRAWLING || d.Status == DocumentStatus.PROCESSING)
            .ToListAsync(cancellationToken);

        foreach (var doc in stuck)
        {
            doc.Status = DocumentStatus.FAILED;
            doc.ErrorMessage = recoveryMessage;
        }

        return stuck.Count > 0 ? await _context.SaveChangesAsync(cancellationToken) : 0;
    }

    private IQueryable<Document> BuildFilteredQuery(DocumentQueryFilter filter)
    {
        var query = _context.Documents.AsQueryable();

        if (filter.ActiveOnly.HasValue)
        {
            query = query.Where(d => d.IsActive == filter.ActiveOnly.Value);
        }

        if (filter.Status.HasValue)
        {
            query = query.Where(d => d.Status == filter.Status.Value);
        }

        if (filter.DocumentType.HasValue)
        {
            query = query.Where(d => d.DocumentType == filter.DocumentType.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            var clean = filter.Keyword.Trim().ToLower();
            query = query.Where(d => d.DocumentName.ToLower().Contains(clean) || d.LinkUrl.ToLower().Contains(clean));
        }

        query = query.ApplyDateRange(d => d.CreatedDate, filter.FromDate, filter.ToDate);
        return query.ApplySafeSorting(DocumentSortMappings.DocumentMappings, filter.SortBy, filter.SortOrder, defaultSortExpression: d => d.CreatedDate, defaultSortOrder: SortOrder.Desc);
    }
}
