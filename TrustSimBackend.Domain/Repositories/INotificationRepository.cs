using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;

namespace TrustSimBackend.Domain.Repositories;

/// <summary>
/// Repository Interface quản lý Thông báo người dùng (Notification).
/// </summary>
public interface INotificationRepository
{
    Task<Notification?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<(IReadOnlyList<Notification> Items, int TotalCount)> GetPagedByUserIdAsync(
        Guid userId,
        NotificationQueryFilter filter,
        CancellationToken cancellationToken = default);
    Task<int> GetUnreadCountAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(
        Guid userId,
        NotificationType type,
        string referenceType,
        Guid referenceId,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Chèn bản ghi thông báo với khóa chính xác định (idempotency key) theo cách nguyên tử ở DB.
    /// Trả về true nếu bản ghi mới được tạo thành công; trả về false nếu đã tồn tại (xung đột PK).
    /// </summary>
    Task<bool> TryInsertIdempotentAsync(Notification notification, CancellationToken cancellationToken = default);
    Task AddAsync(Notification notification, CancellationToken cancellationToken = default);
    void Update(Notification notification);
}
