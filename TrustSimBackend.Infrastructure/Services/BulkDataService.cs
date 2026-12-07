using Microsoft.EntityFrameworkCore;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Triển khai dịch vụ thao tác cơ sở dữ liệu hàng loạt theo từng batch trong transaction bằng EF Core.
/// Tránh lỗi non-composable FromSql khi entity có Global Query Filter (ISoftDelete) trên PostgreSQL.
/// </summary>
public class BulkDataService : IBulkDataService
{
    private const int DefaultBatchSize = 1000;
    private readonly TrustSimDbContext _context;

    public BulkDataService(TrustSimDbContext context)
    {
        _context = context;
    }

    public async Task BulkInsertAsync<T>(
        IList<T> entities,
        Action<BulkOperationOptions>? configureOptions = null,
        CancellationToken cancellationToken = default) where T : class
    {
        if (entities == null || entities.Count == 0)
        {
            return;
        }

        var options = BuildOptions(configureOptions);
        var batchSize = options.BatchSize > 0 ? options.BatchSize : DefaultBatchSize;

        await ExecuteInTransactionAsync(async () =>
        {
            var prevAutoDetect = _context.ChangeTracker.AutoDetectChangesEnabled;
            _context.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                foreach (var chunk in entities.Chunk(batchSize))
                {
                    await _context.Set<T>().AddRangeAsync(chunk, cancellationToken);
                    await _context.SaveChangesAsync(cancellationToken);

                    if (!options.TrackingEntities)
                    {
                        DetachEntities(chunk);
                    }
                }
            }
            finally
            {
                _context.ChangeTracker.AutoDetectChangesEnabled = prevAutoDetect;
            }
        }, cancellationToken);
    }

    public async Task BulkUpdateAsync<T>(
        IList<T> entities,
        Action<BulkOperationOptions>? configureOptions = null,
        CancellationToken cancellationToken = default) where T : class
    {
        if (entities == null || entities.Count == 0)
        {
            return;
        }

        var options = BuildOptions(configureOptions);
        var batchSize = options.BatchSize > 0 ? options.BatchSize : DefaultBatchSize;

        await ExecuteInTransactionAsync(async () =>
        {
            var prevAutoDetect = _context.ChangeTracker.AutoDetectChangesEnabled;
            _context.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                foreach (var chunk in entities.Chunk(batchSize))
                {
                    _context.Set<T>().UpdateRange(chunk);
                    await _context.SaveChangesAsync(cancellationToken);

                    if (!options.TrackingEntities)
                    {
                        DetachEntities(chunk);
                    }
                }
            }
            finally
            {
                _context.ChangeTracker.AutoDetectChangesEnabled = prevAutoDetect;
            }
        }, cancellationToken);
    }

    public async Task BulkDeleteAsync<T>(
        IList<T> entities,
        Action<BulkOperationOptions>? configureOptions = null,
        CancellationToken cancellationToken = default) where T : class
    {
        if (entities == null || entities.Count == 0)
        {
            return;
        }

        var options = BuildOptions(configureOptions);
        var batchSize = options.BatchSize > 0 ? options.BatchSize : DefaultBatchSize;

        await ExecuteInTransactionAsync(async () =>
        {
            var prevAutoDetect = _context.ChangeTracker.AutoDetectChangesEnabled;
            _context.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                foreach (var chunk in entities.Chunk(batchSize))
                {
                    _context.Set<T>().RemoveRange(chunk);
                    await _context.SaveChangesAsync(cancellationToken);
                }
            }
            finally
            {
                _context.ChangeTracker.AutoDetectChangesEnabled = prevAutoDetect;
            }
        }, cancellationToken);
    }

    public async Task BulkInsertOrUpdateAsync<T>(
        IList<T> entities,
        Action<BulkOperationOptions>? configureOptions = null,
        CancellationToken cancellationToken = default) where T : class
    {
        // Upsert an toàn cho thực thể mới khi chưa có cơ chế merge riêng
        await BulkInsertAsync(entities, configureOptions, cancellationToken);
    }

    public async Task BulkReadAsync<T>(
        IList<T> entities,
        Action<BulkOperationOptions>? configureOptions = null,
        CancellationToken cancellationToken = default) where T : class
    {
        await Task.CompletedTask;
    }

    public async Task TruncateAsync<T>(CancellationToken cancellationToken = default) where T : class
    {
        var all = await _context.Set<T>().IgnoreQueryFilters().ToListAsync(cancellationToken);
        if (all.Count > 0)
        {
            await BulkDeleteAsync(all, cancellationToken: cancellationToken);
        }
    }

    private async Task ExecuteInTransactionAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        if (!_context.Database.IsRelational() || _context.Database.CurrentTransaction != null)
        {
            await action();
            return;
        }

        await using var tx = await _context.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await action();
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private void DetachEntities<T>(IEnumerable<T> entities) where T : class
    {
        foreach (var entity in entities)
        {
            var entry = _context.Entry(entity);
            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private static BulkOperationOptions BuildOptions(Action<BulkOperationOptions>? configureOptions)
    {
        var options = new BulkOperationOptions();
        configureOptions?.Invoke(options);
        return options;
    }
}
