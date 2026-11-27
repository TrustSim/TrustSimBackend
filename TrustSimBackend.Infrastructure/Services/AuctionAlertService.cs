using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.Alerts;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Services;

public class AuctionAlertService(TrustSimDbContext db, ISystemClock clock, IOptions<AuctionAlertSettings> settings) : IAuctionAlertService
{
    // Shared transaction lock orders preference edits, quota reservations and matching across API instances.
    internal static async Task LockAsync(TrustSimDbContext db, CancellationToken ct)
    {
        if (db.Database.IsRelational())
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(826341902)", ct);
    }

    public async Task<IReadOnlyList<AuctionAlertPreference>> ListAsync(Guid userId, CancellationToken ct)
        => await db.AuctionAlertPreferences.AsNoTracking().Where(x => x.UserId == userId)
            .OrderByDescending(x => x.CreatedAt).ToListAsync(ct);

    public async Task<AuctionAlertOperations> OperationsAsync(CancellationToken ct)
        => new(await db.AuctionAlertEvents.CountAsync(x => x.Status == "PENDING", ct),
            await db.AuctionAlertDeliveries.CountAsync(x => x.Status == "PENDING", ct),
            await db.AuctionAlertEvents.Where(x => x.Status == "PENDING").MinAsync(x => (DateTime?)x.DueAtUtc, ct),
            await db.AuctionAlertEvents.AsNoTracking().Where(x => x.Attempts > 0 && x.Status != "COMPLETED")
                .OrderBy(x => x.DueAtUtc).Take(100).ToListAsync(ct),
            await db.AuctionAlertDeliveries.AsNoTracking().Where(x => x.Attempts > 0 && x.Status != "DELIVERED")
                .OrderBy(x => x.NextAttemptAtUtc).Take(100).ToListAsync(ct));

    public Task RetryAsync(Guid id, bool delivery, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(db, ct);
            var now = clock.UtcNow;
            var affected = delivery
                ? await db.AuctionAlertDeliveries.Where(x => x.Id == id && x.Status == "MANUAL_RECOVERY")
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "PENDING").SetProperty(x => x.Attempts, 0)
                        .SetProperty(x => x.NextAttemptAtUtc, now).SetProperty(x => x.LeaseUntilUtc, (DateTime?)null)
                        .SetProperty(x => x.LeaseToken, (Guid?)null), ct)
                : await db.AuctionAlertEvents.Where(x => x.Id == id && x.Status == "MANUAL_RECOVERY")
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "PENDING").SetProperty(x => x.Attempts, 0).SetProperty(x => x.DueAtUtc, now), ct);
            if (affected == 0) throw new NotFoundException("Không có tác vụ cần phục hồi thủ công với ID này.");
            await tx.CommitAsync(ct);
        });

    public Task<AuctionAlertPreference> SaveAsync(Guid userId, Guid? id, AuctionAlertInput input, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await LockAsync(db, ct);
            await ValidateAsync(input, ct);
            if (!await db.UserAccounts.AnyAsync(x => x.Id == userId && x.IsActive, ct))
                throw new BadRequestException("Tài khoản không hoạt động.");
            var p = id.HasValue ? await OwnedAsync(userId, id.Value, ct) : new AuctionAlertPreference { UserId = userId, CreatedAt = clock.UtcNow };
            if (id.HasValue && p.Version != input.ExpectedVersion) throw new AuctionAlertConflictException();
            if (!id.HasValue && await db.AuctionAlertPreferences.CountAsync(x => x.UserId == userId, ct) >= settings.Value.MaxPreferences)
                throw new BadRequestException($"Chỉ lưu tối đa {settings.Value.MaxPreferences} nhu cầu. Hãy sửa hoặc xóa nhu cầu cũ.");
            p.Name = input.Name.Trim(); p.IsEnabled = input.IsEnabled; p.AuctionType = input.AuctionType;
            p.CarrierId = input.CarrierId; p.CategoryId = input.CategoryId;
            p.MinPrice = input.MinPrice; p.MaxPrice = input.MaxPrice; p.UpdatedAt = clock.UtcNow;
            if (id.HasValue) p.Version++; else db.AuctionAlertPreferences.Add(p);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return p;
        });

    public Task DeleteAsync(Guid userId, Guid id, long expectedVersion, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await LockAsync(db, ct);
            var p = await OwnedAsync(userId, id, ct);
            if (p.Version != expectedVersion) throw new AuctionAlertConflictException();
            db.AuctionAlertPreferences.Remove(p);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
        });

    private async Task<AuctionAlertPreference> OwnedAsync(Guid userId, Guid id, CancellationToken ct)
        => await db.AuctionAlertPreferences.SingleOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct)
            ?? throw new NotFoundException("Không tìm thấy nhu cầu đã lưu.");

    private async Task ValidateAsync(AuctionAlertInput x, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(x.Name) || x.Name.Trim().Length > 100)
            throw new BadRequestException("Tên nhu cầu phải có từ 1 đến 100 ký tự.");
        if (x.AuctionType == null && x.CarrierId == null && x.CategoryId == null && (x.MinPrice == null || x.MinPrice == 0) && x.MaxPrice == null)
            throw new BadRequestException("Chọn ít nhất một tiêu chí để nhận gợi ý phù hợp.");
        if (x.AuctionType.HasValue && !Enum.IsDefined(x.AuctionType.Value)) throw new BadRequestException("Kiểu đấu giá không hợp lệ.");
        if (x.MinPrice < 0 || x.MaxPrice <= 0 || x.MinPrice > x.MaxPrice || x.MinPrice > 9999999999999999m || x.MaxPrice > 9999999999999999m
            || (x.MinPrice.HasValue && decimal.Truncate(x.MinPrice.Value) != x.MinPrice) || (x.MaxPrice.HasValue && decimal.Truncate(x.MaxPrice.Value) != x.MaxPrice))
            throw new BadRequestException("Khoảng giá VND không hợp lệ; dùng số nguyên và giá tối đa không nhỏ hơn giá tối thiểu.");
        if (x.CarrierId.HasValue && !await db.SimCarriers.AnyAsync(c => c.Id == x.CarrierId && c.IsActive, ct)) throw new BadRequestException("Nhà mạng không hợp lệ.");
        if (x.CategoryId.HasValue && !await db.SimCategories.AnyAsync(c => c.Id == x.CategoryId && c.IsActive, ct)) throw new BadRequestException("Danh mục không hợp lệ.");
    }
}
