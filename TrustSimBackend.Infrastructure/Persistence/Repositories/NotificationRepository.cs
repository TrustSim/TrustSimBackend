using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using NpgsqlTypes;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence.Extensions;
using TrustSimBackend.Infrastructure.Persistence.SortMappings;

namespace TrustSimBackend.Infrastructure.Persistence.Repositories;

public class NotificationRepository : INotificationRepository
{
    private readonly TrustSimDbContext _context;

    public NotificationRepository(TrustSimDbContext context)
    {
        _context = context;
    }

    public async Task<Notification?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.Notifications.FirstOrDefaultAsync(n => n.Id == id && !n.IsDeleted, cancellationToken);
    }

    public async Task<(IReadOnlyList<Notification> Items, int TotalCount)> GetPagedByUserIdAsync(
        Guid userId,
        NotificationQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Notifications
            .AsNoTracking()
            .Where(n => n.UserId == userId && !n.IsDeleted);

        if (filter.IsRead.HasValue)
        {
            query = query.Where(n => n.IsRead == filter.IsRead.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            var kw = filter.Keyword.Trim().ToLower();
            query = query.Where(n =>
                n.Title.ToLower().Contains(kw) ||
                n.Content.ToLower().Contains(kw));
        }

        if (filter.FromDate.HasValue)
        {
            query = query.Where(n => n.CreatedDate >= filter.FromDate.Value);
        }

        if (filter.ToDate.HasValue)
        {
            query = query.Where(n => n.CreatedDate <= filter.ToDate.Value);
        }

        query = query.ApplySafeSorting(SystemSortMappings.NotificationMappings, filter.SortBy, filter.SortOrder, defaultSortExpression: n => n.CreatedDate, defaultSortOrder: SortOrder.Desc);
        return await query.ToPagedTupleAsync(filter.PageIndex, filter.PageSize, cancellationToken);
    }

    public async Task<int> GetUnreadCountAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _context.Notifications
            .CountAsync(n => n.UserId == userId && !n.IsRead && !n.IsDeleted, cancellationToken);
    }

    public async Task<bool> ExistsAsync(
        Guid userId,
        NotificationType type,
        string referenceType,
        Guid referenceId,
        CancellationToken cancellationToken = default)
    {
        return await _context.Notifications
            .AsNoTracking()
            .AnyAsync(n =>
                n.UserId == userId &&
                n.NotificationType == type &&
                n.ReferenceType == referenceType &&
                n.ReferenceId == referenceId &&
                !n.IsDeleted,
                cancellationToken);
    }

    private static readonly SemaphoreSlim InMemoryAtomicInsertLock = new(1, 1);

    /// <summary>
    /// Sinh câu SQL INSERT ... ON CONFLICT DO NOTHING từ metadata thực tế của EF Core model
    /// (khớp tên bảng/cột snake_case của PostgreSQL như notifications, id, user_id, is_active...).
    /// </summary>
    public static string BuildPostgreSqlIdempotentInsertSql(IModel model)
    {
        var entityType = model.FindEntityType(typeof(Notification))
            ?? throw new InvalidOperationException("Không tìm thấy EF Core metadata cho entity Notification.");

        var tableName = entityType.GetTableName() ?? "notifications";
        var schema = entityType.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(tableName, schema);

        string Col(string propertyName) =>
            entityType.FindProperty(propertyName)?.GetColumnName(storeObject)
            ?? throw new InvalidOperationException($"Không tìm thấy ánh xạ cột cho thuộc tính Notification.{propertyName}.");

        var qualifiedTable = string.IsNullOrWhiteSpace(schema)
            ? $"\"{tableName}\""
            : $"\"{schema}\".\"{tableName}\"";

        var idCol = Col(nameof(Notification.Id));
        var columns = new[]
        {
            idCol,
            Col(nameof(Notification.UserId)),
            Col(nameof(Notification.Title)),
            Col(nameof(Notification.Content)),
            Col(nameof(Notification.NotificationType)),
            Col(nameof(Notification.ReferenceType)),
            Col(nameof(Notification.ReferenceId)),
            Col(nameof(Notification.MetadataJson)),
            Col(nameof(Notification.ActionUrl)),
            Col(nameof(Notification.IsRead)),
            Col(nameof(Notification.ReadAt)),
            Col(nameof(Notification.IsActive)),
            Col(nameof(Notification.CreatedDate)),
            Col(nameof(Notification.CreatedBy)),
            Col(nameof(Notification.UpdatedDate)),
            Col(nameof(Notification.UpdatedBy)),
            Col(nameof(Notification.IsDeleted)),
            Col(nameof(Notification.DeletedDate)),
            Col(nameof(Notification.DeletedBy))
        };

        var colList = string.Join(", ", columns.Select(c => $"\"{c}\""));
        return $"""
            INSERT INTO {qualifiedTable} ({colList})
            VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14, @p15, @p16, @p17, @p18)
            ON CONFLICT ("{idCol}") DO NOTHING
            """;
    }

    public async Task<bool> TryInsertIdempotentAsync(Notification notification, CancellationToken cancellationToken = default)
    {
        // Chuẩn hóa đầy đủ trường audit & timestamp UTC (tương đương AuditableEntityInterceptor khi bỏ qua EF SaveChanges)
        var utcNow = DateTime.UtcNow;
        notification.CreatedDate = notification.CreatedDate == default
            ? utcNow
            : DateTime.SpecifyKind(notification.CreatedDate.ToUniversalTime(), DateTimeKind.Utc);
        notification.UpdatedDate = notification.UpdatedDate == default
            ? notification.CreatedDate
            : DateTime.SpecifyKind(notification.UpdatedDate.ToUniversalTime(), DateTimeKind.Utc);
        notification.CreatedBy ??= "System";
        notification.UpdatedBy ??= "System";
        if (notification.ReadAt.HasValue)
        {
            notification.ReadAt = DateTime.SpecifyKind(notification.ReadAt.Value.ToUniversalTime(), DateTimeKind.Utc);
        }
        if (notification.DeletedDate.HasValue)
        {
            notification.DeletedDate = DateTime.SpecifyKind(notification.DeletedDate.Value.ToUniversalTime(), DateTimeKind.Utc);
        }

        if (_context.Database.IsRelational())
        {
            var sql = BuildPostgreSqlIdempotentInsertSql(_context.Model);
            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = notification.Id },
                new NpgsqlParameter("p1", NpgsqlDbType.Uuid) { Value = notification.UserId },
                new NpgsqlParameter("p2", NpgsqlDbType.Varchar) { Value = notification.Title },
                new NpgsqlParameter("p3", NpgsqlDbType.Varchar) { Value = notification.Content },
                new NpgsqlParameter("p4", NpgsqlDbType.Varchar) { Value = notification.NotificationType.ToString() },
                new NpgsqlParameter("p5", NpgsqlDbType.Varchar) { Value = (object?)notification.ReferenceType ?? DBNull.Value },
                new NpgsqlParameter("p6", NpgsqlDbType.Uuid) { Value = (object?)notification.ReferenceId ?? DBNull.Value },
                new NpgsqlParameter("p7", NpgsqlDbType.Varchar) { Value = (object?)notification.MetadataJson ?? DBNull.Value },
                new NpgsqlParameter("p8", NpgsqlDbType.Varchar) { Value = (object?)notification.ActionUrl ?? DBNull.Value },
                new NpgsqlParameter("p9", NpgsqlDbType.Boolean) { Value = notification.IsRead },
                new NpgsqlParameter("p10", NpgsqlDbType.TimestampTz) { Value = (object?)notification.ReadAt ?? DBNull.Value },
                new NpgsqlParameter("p11", NpgsqlDbType.Boolean) { Value = notification.IsActive },
                new NpgsqlParameter("p12", NpgsqlDbType.TimestampTz) { Value = notification.CreatedDate },
                new NpgsqlParameter("p13", NpgsqlDbType.Text) { Value = (object?)notification.CreatedBy ?? DBNull.Value },
                new NpgsqlParameter("p14", NpgsqlDbType.TimestampTz) { Value = notification.UpdatedDate },
                new NpgsqlParameter("p15", NpgsqlDbType.Text) { Value = (object?)notification.UpdatedBy ?? DBNull.Value },
                new NpgsqlParameter("p16", NpgsqlDbType.Boolean) { Value = notification.IsDeleted },
                new NpgsqlParameter("p17", NpgsqlDbType.TimestampTz) { Value = (object?)notification.DeletedDate ?? DBNull.Value },
                new NpgsqlParameter("p18", NpgsqlDbType.Text) { Value = (object?)notification.DeletedBy ?? DBNull.Value }
            };

            var rowsAffected = await _context.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            return rowsAffected == 1;
        }

        // Nhánh không phải relational (EF Core InMemory trong unit test): khóa nguyên tử theo PK Id
        await InMemoryAtomicInsertLock.WaitAsync(cancellationToken);
        try
        {
            var exists = await _context.Notifications
                .AsNoTracking()
                .AnyAsync(n => n.Id == notification.Id, cancellationToken);
            if (exists)
            {
                return false;
            }

            await _context.Notifications.AddAsync(notification, cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        finally
        {
            InMemoryAtomicInsertLock.Release();
        }
    }

    public async Task AddAsync(Notification notification, CancellationToken cancellationToken = default)
    {
        await _context.Notifications.AddAsync(notification, cancellationToken);
    }

    public void Update(Notification notification)
    {
        _context.Notifications.Update(notification);
    }
}
