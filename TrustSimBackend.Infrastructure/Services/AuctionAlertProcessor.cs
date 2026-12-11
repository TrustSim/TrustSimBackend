using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.Alerts;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.System.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Services;

public class AuctionAlertProcessor(TrustSimDbContext db, ISystemClock clock, IOptions<AuctionAlertSettings> options,
    IAuctionRealtimeNotifier realtime, ILogger<AuctionAlertProcessor> logger)
{
    private static readonly Meter Meter = new("TrustSim.AuctionAlerts");
    private static readonly Counter<long> Created = Meter.CreateCounter<long>("auction_alerts.inbox_created");
    private static readonly Counter<long> QuotaSkipped = Meter.CreateCounter<long>("auction_alerts.quota_skipped");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("auction_alerts.inbox_latency_seconds");

    public async Task ProcessAsync(CancellationToken ct, bool dispatchRealtime = true)
    {
        if (!options.Value.Enabled) return;
        Guid? eventId = null;
        var latencies = new List<double>();
        var quotaCount = 0;
        try
        {
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                latencies.Clear(); quotaCount = 0;
                await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
                await AuctionAlertService.LockAsync(db, ct);
                var now = clock.UtcNow;
                var e = await db.AuctionAlertEvents.Where(x => x.Status == "PENDING" && x.DueAtUtc <= now)
                    .OrderBy(x => x.DueAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
                if (e == null) return;
                eventId = e.Id;
                // Lock the auction until inbox commit, so cancellation/status changes cannot interleave.
                if (db.Database.IsRelational())
                    await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM auctions WHERE id = {e.AuctionId} FOR UPDATE", ct);
                var a = await db.Auctions.Include(x => x.SimNumber)!.ThenInclude(x => x!.PhonePrefix)!.ThenInclude(x => x!.SimCarrier)
                    .Include(x => x.SimNumber)!.ThenInclude(x => x!.SimCategoryMappings).SingleOrDefaultAsync(x => x.Id == e.AuctionId, ct);
                now = clock.UtcNow;
                if (a == null || a.SimNumber == null || !a.SimNumber.IsActive || !CanSend(a, e, now, options.Value))
                {
                    if (a is { IsActive: true, SimNumber.IsActive: true }
                        && (a.AuctionStatus == AuctionStatus.DRAFT || a.AuctionStatus == AuctionStatus.SCHEDULE && now < a.RegistrationStartAt)
                        && now < a.StartAt && now < a.RegistrationEndAt)
                    {
                        e.DueAtUtc = now < a.RegistrationStartAt ? a.RegistrationStartAt : now.AddMinutes(1);
                        logger.LogInformation(
                            "[AuctionAlerts] Defer event {EventId} for auction {AuctionId}: status={Status}, regStart={RegStart:O}, dueAt={DueAt:O}",
                            e.Id, e.AuctionId, a.AuctionStatus, a.RegistrationStartAt, e.DueAtUtc);
                    }
                    else
                    {
                        var reason = a == null
                            ? "Không tìm thấy phiên đấu giá."
                            : a.SimNumber == null || !a.SimNumber.IsActive
                                ? "SIM không còn hoạt động."
                                : a.AuctionStatus != AuctionStatus.SCHEDULE || !a.IsActive
                                    ? $"Phiên ở trạng thái {a.AuctionStatus} (IsActive={a.IsActive}), không mở đăng ký."
                                    : $"Cửa sổ đăng ký không còn đủ thời gian (now={now:O}, regEnd={a.RegistrationEndAt:O}, startAt={a.StartAt:O}, minRemain={options.Value.MinRemainingMinutes}m).";
                        e.Status = "SKIPPED";
                        e.LastError = reason;
                        logger.LogInformation(
                            "[AuctionAlerts] Skipped event {EventId} for auction {AuctionId}: {Reason}",
                            e.Id, e.AuctionId, reason);
                    }
                }
                else
                {
                    var carrier = a.SimNumber?.PhonePrefix?.SimCarrierId;
                    var categories = a.SimNumber?.SimCategoryMappings.Select(x => x.SimCategoryId).ToArray() ?? [];
                    var candidates = db.AuctionAlertPreferences.Where(p => p.IsEnabled && p.CreatedAt <= e.CreatedAtUtc
                        && (e.Cursor == null || p.Id.CompareTo(e.Cursor.Value) > 0)
                        && (p.AuctionType == null || p.AuctionType == a.AuctionType)
                        && (p.CarrierId == null || p.CarrierId == carrier)
                        && (p.CategoryId == null || categories.Contains(p.CategoryId.Value))
                        && (p.MinPrice == null || p.MinPrice <= a.StartingPrice) && (p.MaxPrice == null || p.MaxPrice >= a.StartingPrice)
                        && p.UserId != a.AuthorId && db.UserAccounts.Any(u => u.Id == p.UserId && u.IsActive)
                        && !db.AuctionParticipants.Any(r => r.UserAccountId == p.UserId && r.AuctionId == a.Id)
                        && !db.AuctionParticipants.Any(r => r.UserAccountId == p.UserId
                            && (r.Status == ParticipantStatus.REGISTERED || r.Status == ParticipantStatus.DEPOSIT_PAID)
                            && r.Auction != null && (r.Auction.AuctionStatus == AuctionStatus.SCHEDULE || r.Auction.AuctionStatus == AuctionStatus.ACTIVE)
                            && r.Auction.StartAt < a.EndAt && r.Auction.EndAt > a.StartAt));
                    var batch = await candidates.OrderBy(x => x.Id).Take(options.Value.BatchSize).ToListAsync(ct);
                    var recipients = batch.Select(p => p.UserId).Distinct().ToArray();
                    var existing = (await db.AuctionAlertDeliveries.Where(d => d.AuctionId == a.Id && recipients.Contains(d.UserId))
                        .Select(d => d.UserId).ToListAsync(ct)).ToHashSet();
                    var recent = await db.AuctionAlertDeliveries.Where(d => recipients.Contains(d.UserId) && d.NotificationId != null
                        && d.CreatedAt > now.AddHours(-24)).Select(d => new { d.UserId, d.CreatedAt }).ToListAsync(ct);
                    var recentByUser = recent.ToLookup(d => d.UserId);
                    var seen = new HashSet<Guid>();
                    foreach (var p in batch)
                    {
                        if (!seen.Add(p.UserId) || existing.Contains(p.UserId)) continue;
                        now = clock.UtcNow;
                        if (!CanSend(a, e, now, options.Value)) break;
                        var userRecent = recentByUser[p.UserId];
                        var quota = userRecent.Count(d => d.CreatedAt > now.AddHours(-24)) >= options.Value.DailyLimit
                            || userRecent.Any(d => d.CreatedAt > now.AddHours(-options.Value.MinGapHours));
                        var d = new AuctionAlertDelivery { AuctionId = a.Id, UserId = p.UserId, MatchedPreferenceId = p.Id,
                            CreatedAt = now, NextAttemptAtUtc = now, Status = quota ? "QUOTA_SKIPPED" : "PENDING" };
                        if (quota) { d.LastError = "Đã đạt giới hạn gợi ý."; quotaCount++; }
                        else
                        {
                            var n = new Notification { Id = Guid.NewGuid(), UserId = p.UserId, NotificationType = NotificationType.AUCTION_MATCHED,
                                Title = "Gợi ý phiên đấu giá phù hợp", ReferenceType = "Auction", ReferenceId = a.Id, ActionUrl = $"/auctions/{a.Id}",
                                Content = $"SIM {a.SimNumber?.PhoneNumber} · {a.SimNumber?.PhonePrefix?.SimCarrier?.CarrierName} · {a.AuctionType} · Giá khởi điểm {a.StartingPrice:N0} VND · Hạn đăng ký {a.RegistrationEndAt:HH:mm dd/MM/yyyy} UTC.",
                                MetadataJson = JsonSerializer.Serialize(new { phoneNumber = a.SimNumber?.PhoneNumber, carrierName = a.SimNumber?.PhonePrefix?.SimCarrier?.CarrierName,
                                    auctionType = a.AuctionType.ToString(), startingPrice = a.StartingPrice, registrationEndAt = a.RegistrationEndAt }), CreatedDate = now };
                            db.Notifications.Add(n); d.NotificationId = n.Id;
                            p.LastSentAt = now;
                            var eligibleAt = a.RegistrationStartAt > e.CreatedAtUtc ? a.RegistrationStartAt : e.CreatedAtUtc;
                            latencies.Add(Math.Max(0, (now - eligibleAt).TotalSeconds));
                        }
                        db.AuctionAlertDeliveries.Add(d);
                    }
                    if (batch.Count > 0) e.Cursor = batch[^1].Id;
                    if (batch.Count < options.Value.BatchSize) e.Status = "COMPLETED";
                    // Rotate busy events for fairness; the next cursor batch runs on the next tick.
                    else e.DueAtUtc = now.AddSeconds(1);
                    logger.LogInformation(
                        "[AuctionAlerts] Processed event {EventId} for auction {AuctionId} (carrier={CarrierId}, categories={CategoryCount}, price={StartingPrice}): candidates={Candidates}, created={Created}, quotaSkipped={QuotaSkipped}, status={Status}",
                        e.Id, a.Id, carrier, categories.Length, a.StartingPrice, batch.Count, latencies.Count, quotaCount, e.Status);
                }
                await db.SaveChangesAsync(ct);
                if (tx != null) await tx.CommitAsync(ct);
            });
            Created.Add(latencies.Count); QuotaSkipped.Add(quotaCount);
            foreach (var latency in latencies) Latency.Record(latency);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            if (eventId.HasValue)
            {
                await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    db.ChangeTracker.Clear();
                    await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
                    await AuctionAlertService.LockAsync(db, ct);
                    var e = await db.AuctionAlertEvents.SingleOrDefaultAsync(x => x.Id == eventId && x.Status == "PENDING", ct);
                    if (e != null)
                    {
                        e.Attempts++; e.LastError = ex.Message[..Math.Min(1000, ex.Message.Length)];
                        e.DueAtUtc = clock.UtcNow.AddSeconds(Math.Min(300, Math.Pow(2, e.Attempts) * 5));
                        if (e.Attempts >= 8) e.Status = "MANUAL_RECOVERY";
                        await db.SaveChangesAsync(ct);
                    }
                    if (tx != null) await tx.CommitAsync(ct);
                });
            }
            logger.LogError(ex, "Auction alert event {EventId} failed", eventId);
        }
        if (dispatchRealtime) await DispatchAsync(ct);
    }

    public static bool CanSend(Auction a, AuctionAlertEvent e, DateTime now, AuctionAlertSettings s)
    {
        var end = a.RegistrationEndAt < a.StartAt ? a.RegistrationEndAt : a.StartAt;
        var opened = a.RegistrationStartAt > e.CreatedAtUtc ? a.RegistrationStartAt : e.CreatedAtUtc;
        var minimum = TimeSpan.FromMinutes(s.MinRemainingMinutes);
        if (s.AllowShortRegistrationWindow && end - opened < minimum) minimum = TimeSpan.FromTicks(Math.Max(0, (end - opened).Ticks / 2));
        return a.AuctionStatus == AuctionStatus.SCHEDULE && a.IsActive && now >= a.RegistrationStartAt && now < end && end - now >= minimum;
    }

    public async Task DispatchAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled) return;
        db.ChangeTracker.Clear();
        var now = clock.UtcNow;
        var ids = await db.AuctionAlertDeliveries.AsNoTracking().Where(x => x.Status == "PENDING" && x.NextAttemptAtUtc <= now
            && (x.LeaseUntilUtc == null || x.LeaseUntilUtc < now)).OrderBy(x => x.NextAttemptAtUtc).Select(x => x.Id).Take(50).ToListAsync(ct);
        foreach (var id in ids)
        {
            var claimNow = clock.UtcNow;
            var token = Guid.NewGuid();
            var claim = db.AuctionAlertDeliveries.Where(x => x.Id == id && x.Status == "PENDING" && (x.LeaseUntilUtc == null || x.LeaseUntilUtc < claimNow));
            if (await claim.ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseToken, token).SetProperty(x => x.LeaseUntilUtc, claimNow.AddMinutes(2)), ct) != 1) continue;
            var d = await db.AuctionAlertDeliveries.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var owned = db.AuctionAlertDeliveries.Where(x => x.Id == id && x.LeaseToken == token);
            try
            {
                var n = await db.Notifications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == d.NotificationId, ct);
                if (n != null)
                    await realtime.NotifyPersonalNotificationAsync(n.UserId, new NotificationDto { Id = n.Id, UserId = n.UserId, Title = n.Title,
                        Content = n.Content, NotificationType = n.NotificationType, ReferenceType = n.ReferenceType, ReferenceId = n.ReferenceId,
                        MetadataJson = n.MetadataJson, ActionUrl = n.ActionUrl, IsRead = n.IsRead, CreatedDate = n.CreatedDate }, ct);
                await owned.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DELIVERED").SetProperty(x => x.DeliveredAt, clock.UtcNow)
                    .SetProperty(x => x.LeaseUntilUtc, (DateTime?)null).SetProperty(x => x.LastError, (string?)null), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var attempt = d.Attempts + 1;
                await owned.ExecuteUpdateAsync(s => s.SetProperty(x => x.Attempts, attempt).SetProperty(x => x.Status, attempt >= 8 ? "MANUAL_RECOVERY" : "PENDING")
                    .SetProperty(x => x.NextAttemptAtUtc, clock.UtcNow.AddSeconds(Math.Min(300, 5 * Math.Pow(2, attempt))))
                    .SetProperty(x => x.LeaseUntilUtc, (DateTime?)null).SetProperty(x => x.LastError, ex.Message.Substring(0, Math.Min(1000, ex.Message.Length))), ct);
                logger.LogWarning(ex, "Auction alert realtime {DeliveryId} failed", id);
            }
        }
    }
}
