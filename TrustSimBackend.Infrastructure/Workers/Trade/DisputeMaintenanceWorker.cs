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
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Application.Features.Dispute;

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
        using var payload = JsonDocument.Parse(m.PayloadJson);
        var root = payload.RootElement;
        var outcome = root.TryGetProperty("outcome", out var outcomeValue) && outcomeValue.ValueKind == JsonValueKind.String
            ? outcomeValue.GetString()! : t.Status.ToString();
        var summary = root.TryGetProperty("summary", out var summaryValue) && summaryValue.ValueKind == JsonValueKind.String
            ? summaryValue.GetString() : t.AdminResolutionNotes;
        var resolvedAt = root.TryGetProperty("resolvedAt", out var resolvedValue) && resolvedValue.ValueKind == JsonValueKind.String
            ? resolvedValue.GetDateTime() : t.ResolvedAt;
        DisputeSettlementDto? settlement = null;
        if (m.Action == "SETTLED")
        {
            settlement = root.GetProperty("settlement").Deserialize<DisputeSettlementDto>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidOperationException("Settlement notification requires the committed financial result.");
            await queue.CancelJobAsync(t.TradeTransaction!.AuctionId, AuctionDelayJobTypes.TRANSFER_DEADLINE, ct);
            await queue.CancelJobAsync(t.TradeTransaction.AuctionId, AuctionDelayJobTypes.LIQUIDATION_DEADLINE, ct);
        }
        if (m.Action == "RESUME")
        {
            using var doc = JsonDocument.Parse(m.PayloadJson);
            foreach (var (field, type) in new[] { ("TransferDeadline", AuctionDelayJobTypes.TRANSFER_DEADLINE),
                ("LiquidationDeadline", AuctionDelayJobTypes.LIQUIDATION_DEADLINE) })
                if (doc.RootElement.TryGetProperty(field, out var date) && date.ValueKind != JsonValueKind.Null)
                    await queue.EnqueueJobPreservingLaterAsync(new() { AuctionId = t.TradeTransaction!.AuctionId,
                        JobType = type, ExecuteAt = date.GetDateTime(), ExtraData = t.TradeTransactionId.ToString() }, ct);
        }
        else if (m.Action is not ("CREATED" or "RESOLVED" or "REJECTED" or "EVIDENCE_ADDED" or "EVIDENCE_REQUESTED" or "SETTLED"))
            throw new InvalidOperationException("Unsupported dispute outbox action.");
        var title = m.Action switch {
            "CREATED" => "Đã tiếp nhận phản ánh giao dịch", "RESOLVED" or "REJECTED" => "Khiếu nại đã có kết luận",
            "SETTLED" => settlement!.Action == "SELLER_PAYOUT" ? "Đã giải ngân tiền khiếu nại vào ví" : "Đã hoàn tiền khiếu nại vào ví",
            "EVIDENCE_ADDED" => "Hồ sơ khiếu nại có bằng chứng mới",
            "EVIDENCE_REQUESTED" => "Cần bổ sung bằng chứng khiếu nại", _ => "Hồ sơ phản ánh có cập nhật" };
        var content = $"Hồ sơ giao dịch {t.TradeTransaction!.TradeTransactionCode} có cập nhật. Vui lòng mở hồ sơ để xem chi tiết.";
        if (m.Action is "RESOLVED" or "REJECTED")
        {
            var label = Enum.TryParse<DisputeStatus>(outcome, out var status) ? DisputeFinancialMapping.Outcome(status) : outcome;
            content = $"Giao dịch {t.TradeTransaction.TradeTransactionCode}: {label}. Kết luận: {Shorten(summary, 500)}. Xem hồ sơ để theo dõi trạng thái xử lý tiền.";
        }
        if (settlement != null)
        {
            var amountText = settlement.RecipientAmount.ToString(settlement.RecipientAmount % 1 == 0 ? "N0" : "N2", System.Globalization.CultureInfo.GetCultureInfo("vi-VN"));
            content = $"Giao dịch {t.TradeTransaction.TradeTransactionCode}: đã {(settlement.Action == "SELLER_PAYOUT" ? "giải ngân" : "hoàn")} {amountText} VNĐ vào ví TrustSim của {(settlement.Action == "SELLER_PAYOUT" ? "người bán" : "người mua")}. Đây là ghi có vào ví, chưa phải chuyển về ngân hàng.";
        }
        var settlementMetadata = settlement == null ? null : new { settlement.Id, settlement.Status, settlement.Action,
            settlement.EscrowAmount, settlement.PlatformFeeAmount, settlement.RecipientAmount, settlement.RecipientUserId, settlement.Currency, settlement.SettledAtUtc };
        var recipients = new HashSet<Guid> { t.TradeTransaction!.BuyerId, t.TradeTransaction.SellerId };
        if (m.Action == "EVIDENCE_ADDED" && t.AssignedToUserId is Guid assignee)
            recipients.Add(assignee);
        if (m.Action == "EVIDENCE_REQUESTED" && root.Deserialize<DisputeEvidenceRequestDto>() is { } evidenceRequest)
        {
            if (evidenceRequest.Party == "BUYER") recipients.Remove(t.TradeTransaction.SellerId);
            if (evidenceRequest.Party == "SELLER") recipients.Remove(t.TradeTransaction.BuyerId);
            content = evidenceRequest.Instructions;
        }
        if (m.Action == "CREATED")
            foreach (var id in await db.UserAccounts.AsNoTracking().Where(x => x.IsActive && (x.Role == UserRole.ADMIN || x.Role == UserRole.CONSULTANT)).Select(x => x.Id).ToListAsync(ct)) recipients.Add(id);
        foreach (var recipient in recipients)
            await notifications.TrySendIdempotentNotificationAsync($"DISPUTE:{m.Id:N}:{recipient:N}", recipient,
                m.Action == "CREATED" ? NotificationType.DISPUTE_OPENED : NotificationType.DISPUTE_RESOLVED,
                title, Shorten(content, 1000)!,
                actionUrl: recipient == t.AssignedToUserId
                    ? $"/admin?tab=disputes&ticketId={t.Id}" : $"/disputes/{t.Id}",
                referenceType: "DisputeTicket", referenceId: t.Id,
                metadata: new { ticketId = t.Id, tradeId = t.TradeTransactionId, stage = m.Action, outcome,
                    summary = Shorten(summary, 200), summaryTruncated = summary?.Length > 200, resolvedAt, settlement = settlementMetadata },
                sendEmail: m.Action is "RESOLVED" or "REJECTED" or "SETTLED", cancellationToken: ct);
    }

    private static string? Shorten(string? value, int maxLength)
    {
        if (value == null || value.Length <= maxLength) return value;
        var end = maxLength - 1;
        if (char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end] + "…";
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
