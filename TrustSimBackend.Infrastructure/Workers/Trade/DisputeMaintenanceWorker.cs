using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Workers.Trade;

public class DisputeOutboxProcessor(TrustSimDbContext db, INotificationService notifications,
    IAuctionDelayQueueService queue, ISystemClock clock, ILogger<DisputeOutboxProcessor> logger)
{
    public async Task<int> ProcessAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var ids = await db.DisputeOutboxMessages.AsNoTracking().Where(x => x.ProcessedAtUtc == null
            && !x.ManualRecoveryRequired && x.AvailableAtUtc <= now && (x.LeaseUntilUtc == null || x.LeaseUntilUtc < now))
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).Select(x => x.Id).Take(10).ToListAsync(ct);
        var processed = 0;
        foreach (var id in ids)
        {
            var token = Guid.NewGuid();
            var lease = db.DisputeOutboxMessages.Where(x => x.Id == id && x.ProcessedAtUtc == null
                && !x.ManualRecoveryRequired && x.AvailableAtUtc <= now && (x.LeaseUntilUtc == null || x.LeaseUntilUtc < now));
            if (await lease.ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseToken, token)
                .SetProperty(x => x.LeaseUntilUtc, now.AddMinutes(2)), ct) != 1) continue;
            var m = await db.DisputeOutboxMessages.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var owned = db.DisputeOutboxMessages.Where(x => x.Id == id && x.LeaseToken == token);
            try
            {
                await Dispatch(m, ct);
                await owned.ExecuteUpdateAsync(s => s.SetProperty(x => x.ProcessedAtUtc, clock.UtcNow)
                    .SetProperty(x => x.LeaseUntilUtc, (DateTime?)null).SetProperty(x => x.LastError, (string?)null), ct);
                processed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var attempts = m.Attempts + 1;
                var next = clock.UtcNow.AddSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(attempts, 6))));
                var error = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
                await owned.ExecuteUpdateAsync(s => s.SetProperty(x => x.Attempts, attempts)
                    .SetProperty(x => x.AvailableAtUtc, next).SetProperty(x => x.LeaseUntilUtc, (DateTime?)null)
                    .SetProperty(x => x.LastError, error).SetProperty(x => x.ManualRecoveryRequired, attempts >= 8), ct);
                logger.LogWarning(ex, "Dispute outbox {MessageId} failed ({Attempts}); manual recovery: {Manual}", id, attempts, attempts >= 8);
            }
        }
        return processed;
    }

    private async Task Dispatch(DisputeOutboxMessage m, CancellationToken ct)
    {
        var t = await db.DisputeTickets.AsNoTracking().Include(x => x.TradeTransaction).SingleAsync(x => x.Id == m.TicketId, ct);
        if (m.Action == "RESUME")
        {
            using var doc = JsonDocument.Parse(m.PayloadJson);
            foreach (var (field, type) in new[] { ("TransferDeadline", AuctionDelayJobTypes.TRANSFER_DEADLINE),
                ("LiquidationDeadline", AuctionDelayJobTypes.LIQUIDATION_DEADLINE) })
                if (doc.RootElement.TryGetProperty(field, out var date) && date.ValueKind != JsonValueKind.Null)
                    await queue.EnqueueJobPreservingLaterAsync(new() { AuctionId = t.TradeTransaction!.AuctionId,
                        JobType = type, ExecuteAt = date.GetDateTime(), ExtraData = t.TradeTransactionId.ToString() }, ct);
        }
        else if (m.Action is not ("CREATED" or "RESOLVED" or "REJECTED" or "EVIDENCE_ADDED"))
            throw new InvalidOperationException("Unsupported dispute outbox action.");
        var recipients = new HashSet<Guid> { t.TradeTransaction!.BuyerId, t.TradeTransaction.SellerId };
        if (m.Action == "CREATED")
            foreach (var id in await db.UserAccounts.AsNoTracking().Where(x => x.IsActive && (x.Role == UserRole.ADMIN || x.Role == UserRole.CONSULTANT)).Select(x => x.Id).ToListAsync(ct)) recipients.Add(id);
        foreach (var recipient in recipients)
            await notifications.TrySendIdempotentNotificationAsync($"DISPUTE:{m.Id:N}:{recipient:N}", recipient,
                m.Action == "CREATED" ? NotificationType.DISPUTE_OPENED : NotificationType.DISPUTE_RESOLVED,
                m.Action == "CREATED" ? "Đã tiếp nhận phản ánh giao dịch" : "Hồ sơ phản ánh có cập nhật",
                $"Hồ sơ giao dịch {t.TradeTransaction.TradeTransactionCode} có cập nhật. Vui lòng mở hồ sơ để xem chi tiết. Kết luận không đồng nghĩa đã hoàn tiền hoặc giải ngân.",
                actionUrl: $"/disputes/{t.Id}", referenceType: "DisputeTicket", referenceId: t.Id,
                metadata: new { ticketId = t.Id, tradeId = t.TradeTransactionId, stage = m.Action }, cancellationToken: ct);
    }
}

public class DisputeMaintenanceWorker(IServiceScopeFactory scopes, ILogger<DisputeMaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DisputeOutboxProcessor>().ProcessAsync(stoppingToken);
                var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
                var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
                await db.DisputeAssets.Where(x => x.TicketId == null && x.ExpiresAtUtc < now).ExecuteDeleteAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Dispute maintenance failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
