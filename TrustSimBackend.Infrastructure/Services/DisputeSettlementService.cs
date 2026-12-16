using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Application.Features.Trade.Helpers;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;

namespace TrustSimBackend.Infrastructure.Services;

public static class DisputeFinancialMapping
{
    public static DisputeSettlementDto Map(DisputeFinancialSettlement s) => new(s.Id, "COMPLETED", s.Action,
        s.EscrowAmount, s.PlatformFeeAmount, s.RecipientAmount, s.RecipientUserId, "VND", s.SettledAtUtc, s.Reason);
    public static string Outcome(DisputeStatus status) => status switch {
        DisputeStatus.RESOLVED_FAVOR_BUYER => "Kết luận có lợi cho người mua",
        DisputeStatus.RESOLVED_FAVOR_SELLER => "Kết luận có lợi cho người bán",
        DisputeStatus.REJECTED => "Phản ánh chưa đủ cơ sở", _ => "Đang xem xét" };
}

public class DisputeSettlementService(TrustSimDbContext db, ICurrentUserService user, ISystemClock clock,
    ILedgerService ledger, SellerListingDepositHelper deposits, IDisputeWorkflow workflow, IOptions<PlatformFeeSettings> feeOptions,
    IRedisAuctionCacheService? redisCache = null) : IDisputeSettlementService
{
    private decimal PlatformFeePercent => feeOptions.Value.DefaultFeePercent;
    private static readonly SemaphoreSlim TestGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private Guid Actor => user.IsAuthenticated && user.UserId.HasValue ? user.UserId.Value
        : throw new UnauthorizedException("Vui lòng đăng nhập.");
    private async Task RequireAdmin(CancellationToken ct)
    {
        if (!string.Equals(user.Role, "ADMIN", StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenAccessException("Chỉ ADMIN được xử lý tiền khiếu nại. CONSULTANT chỉ xác minh và ghi kết luận.");
        var actor = Actor;
        if (!await db.UserAccounts.AnyAsync(x => x.Id == actor && x.Role == UserRole.ADMIN && x.IsActive, ct))
            throw new ForbiddenAccessException("Tài khoản quản trị viên không còn quyền hoạt động.");
    }
    private async Task<DisputeTicket> Ticket(Guid id, CancellationToken ct)
    {
        var ticket = await db.DisputeTickets.Include(x => x.TradeTransaction).ThenInclude(x => x!.Escrow)
            .Include(x => x.TradeTransaction).ThenInclude(x => x!.TransferContract)
            .Include(x => x.TradeTransaction).ThenInclude(x => x!.SimTransfer)
            .Include(x => x.TradeTransaction).ThenInclude(x => x!.SimNumber)
            .Include(x => x.TradeTransaction).ThenInclude(x => x!.Auction).ThenInclude(x => x!.AuctionRule)
            .SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Không tìm thấy hồ sơ.");
        if (ticket.TradeTransaction!.BuyerId == Actor || ticket.TradeTransaction.SellerId == Actor)
            throw new ForbiddenAccessException("Không được xử lý tiền cho giao dịch mình tham gia.");
        return ticket;
    }
    private static string? ActionFor(DisputeTicket t) => t.Status switch {
        DisputeStatus.RESOLVED_FAVOR_SELLER => "SELLER_PAYOUT", DisputeStatus.RESOLVED_FAVOR_BUYER => "BUYER_REFUND", _ => null };
    private async Task<string?> Blocked(DisputeTicket t, TradeDisputeHold? h, DisputeFinancialSettlement? settlement, CancellationToken ct)
    {
        var trade = t.TradeTransaction!; var escrow = trade.Escrow;
        if (settlement != null) return "Khoản ký quỹ đã được xử lý trước đó.";
        if (ActionFor(t) == null) return "Cần kết luận có lợi cho người mua hoặc người bán trước khi xử lý tiền.";
        if (trade.TradeTransactionStatus != TradeTransactionStatus.PendingTransfer || h == null || h.ReleasedAtUtc != null)
            return "Giao dịch không còn ở trạng thái tạm giữ để xử lý tiền khiếu nại.";
        if (escrow == null || escrow.EscrowAmount <= 0 || escrow.EscrowStatus is not (EscrowStatus.HELD or EscrowStatus.FROZEN))
            return "Khoản ký quỹ không còn được giữ hoặc không có số tiền hợp lệ.";
        if (!await db.LedgerJournals.AnyAsync(x => x.ReferenceType == "Escrow" && x.ReferenceId == escrow.Id
            && x.TransactionType == LedgerTransactionType.ESCROW_HOLD && x.Status == JournalStatus.POSTED && x.TotalAmount == escrow.EscrowAmount, ct))
            return "Không tìm thấy chứng từ ký quỹ khớp số tiền. Cần đối soát trước khi xử lý.";
        if (await db.LedgerJournals.AnyAsync(x => x.ReferenceType == "Escrow" && x.ReferenceId == escrow.Id
            && (x.TransactionType == LedgerTransactionType.ESCROW_RELEASE || x.TransactionType == LedgerTransactionType.ESCROW_REFUND), ct))
            return "Khoản ký quỹ đã có chứng từ giải ngân/hoàn tiền; không thể chi lần nữa.";
        var recipient = t.Status == DisputeStatus.RESOLVED_FAVOR_BUYER ? trade.BuyerId : trade.SellerId;
        var recipientWallet = await db.Wallets.AsNoTracking().SingleOrDefaultAsync(x => x.UserAccountId == recipient, ct);
        if (recipientWallet == null || recipientWallet.WalletStatus == WalletStatus.LOCKED || recipientWallet.IsAdminFrozen)
            return "Ví nhận tiền không tồn tại hoặc đang bị khóa/đóng băng bởi quản trị viên. Không tự mở khóa ví để giải ngân.";
        if (t.Status == DisputeStatus.RESOLVED_FAVOR_SELLER && (trade.SimTransfer == null
            || trade.TransferContract?.ContractStatus is not (ContractStatus.FULLY_SIGNED or ContractStatus.COMPLETED)))
            return "Chưa có tiến trình bàn giao hoặc hợp đồng đã ký đầy đủ để hoàn tất giao dịch.";
        return null;
    }
    public async Task<DisputeSettlementPreviewDto> PreviewAsync(Guid ticketId, CancellationToken ct)
    {
        await RequireAdmin(ct); var t = await Ticket(ticketId, ct);
        var h = await db.TradeDisputeHolds.AsNoTracking().SingleOrDefaultAsync(x => x.TicketId == ticketId, ct);
        var s = await db.DisputeFinancialSettlements.AsNoTracking().SingleOrDefaultAsync(x => x.TicketId == ticketId, ct);
        var action = ActionFor(t); var amount = t.TradeTransaction!.Escrow?.EscrowAmount ?? 0;
        var fee = action == "SELLER_PAYOUT" ? SimTransferMappingHelper.CalculatePlatformFee(amount, PlatformFeePercent) : 0;
        var blocked = await Blocked(t, h, s, ct);
        return new(ticketId, t.Version, h?.Id, h?.Version, blocked == null, blocked, action,
            amount, fee, amount - fee, action == "SELLER_PAYOUT" ? t.TradeTransaction.SellerId : action == "BUYER_REFUND" ? t.TradeTransaction.BuyerId : null,
            "VND", "TRUSTSIM_WALLET", s == null ? null : DisputeFinancialMapping.Map(s));
    }
    public async Task<DisputeViewDto> SettleAsync(Guid ticketId, DisputeSettlementRequest r, CancellationToken ct)
    {
        await RequireAdmin(ct); var initial = await Ticket(ticketId, ct);
        if (r.RequestId == Guid.Empty || r.ExpectedVersion is null or < 1 || r.ExpectedHoldVersion is null or < 1)
            throw new BadRequestException("Cần requestId, expectedVersion và expectedHoldVersion hợp lệ.");
        var reason = r.Reason?.Trim() ?? "";
        if (reason.Length is < 10 or > 1000) throw new BadRequestException("Lý do xử lý tiền cần từ 10 đến 1000 ký tự.");
        if (r.Action is not ("SELLER_PAYOUT" or "BUYER_REFUND")) throw new BadRequestException("Action không hợp lệ.");
        if (r.Action == "SELLER_PAYOUT" ? !r.TransferCompletedConfirmed || r.TransferNotCompletedConfirmed
            : !r.TransferNotCompletedConfirmed || r.TransferCompletedConfirmed)
            throw new BadRequestException("ADMIN cần xác nhận tình trạng bàn giao phù hợp với hành động xử lý tiền.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
            ticketId, r.Action, reason, r.TransferCompletedConfirmed, r.TransferNotCompletedConfirmed }))));
        var walletsToSyncRedis = new List<(Guid UserId, decimal AvailableBalance, decimal LockedBalance)>();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => {
            walletsToSyncRedis.Clear();
            if (!db.Database.IsRelational()) await TestGate.WaitAsync(ct);
            await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                await db.LockDisputeTradeAsync(initial.TradeTransactionId, ct); db.ChangeTracker.Clear();
                await RequireAdmin(ct); var t = await Ticket(ticketId, ct); var trade = t.TradeTransaction!;
                var replay = await db.DisputeFinancialSettlements.AsNoTracking().SingleOrDefaultAsync(x => x.ActorUserId == Actor && x.RequestId == r.RequestId, ct);
                if (replay != null)
                {
                    if (replay.RequestHash != hash) throw new DisputeStateConflictException("Mã yêu cầu đã được dùng cho nội dung khác.", new { ticketId });
                    if (tx != null) await tx.CommitAsync(ct);
                    return;
                }
                var h = await db.TradeDisputeHolds.SingleOrDefaultAsync(x => x.TicketId == ticketId, ct);
                var existing = await db.DisputeFinancialSettlements.SingleOrDefaultAsync(x => x.TicketId == ticketId, ct);
                if (t.Version != r.ExpectedVersion || h?.Version != r.ExpectedHoldVersion || existing != null || h?.ReleasedAtUtc != null)
                    throw new DisputeStateConflictException("Hồ sơ hoặc khoản tạm giữ đã thay đổi. Hãy xem lại trước khi xử lý tiền.", await workflow.DetailAsync(ticketId, true, ct));
                if (ActionFor(t) != r.Action) throw new BadRequestException("Hành động xử lý tiền phải khớp với kết luận hồ sơ.");
                if (await Blocked(t, h, existing, ct) is { } blocked) throw new BadRequestException(blocked);
                var escrow = trade.Escrow!;
                var walletIds = await db.Wallets.Where(x => x.UserAccountId == trade.BuyerId || x.UserAccountId == trade.SellerId).Select(x => x.Id).ToArrayAsync(ct);
                if (db.Database.IsRelational())
                {
                    // Serialize this workflow's ledger batches, then lock wallets in deterministic order.
                    await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(719379001)", ct);
                    await db.Database.SqlQueryRaw<Guid>("SELECT id FROM wallets WHERE id = ANY(@p0) ORDER BY id FOR UPDATE",
                        new Npgsql.NpgsqlParameter("p0", walletIds)).ToListAsync(ct);
                }
                var recipientId = r.Action == "SELLER_PAYOUT" ? trade.SellerId : trade.BuyerId;
                var recipient = await db.Wallets.SingleAsync(x => x.UserAccountId == recipientId, ct);
                if (recipient.WalletStatus == WalletStatus.LOCKED || recipient.IsAdminFrozen)
                    throw new BadRequestException("Ví nhận tiền đang bị khóa hoặc đóng băng bởi quản trị viên.");
                var activeOwnerships = await db.SimOwnerships.Where(x => x.SimNumberId == trade.SimNumberId && x.OwnershipStatus == OwnershipStatus.ACTIVE).ToListAsync(ct);
                if (r.Action == "BUYER_REFUND" && activeOwnerships.Any(x => x.UserAccountId == trade.BuyerId))
                    throw new BadRequestException("SIM đã ghi nhận thuộc người mua. Cần xử lý hoàn trả SIM trước khi hoàn tiền.");
                if (r.Action == "SELLER_PAYOUT" && activeOwnerships.Any(x => x.UserAccountId != trade.SellerId && x.UserAccountId != trade.BuyerId))
                    throw new BadRequestException("SIM đã có chủ sở hữu khác; không thể hoàn tất giao dịch này.");
                db.DisputeSettlementTradeId = trade.Id;
                var now = clock.UtcNow; var amount = escrow.EscrowAmount;
                var fee = r.Action == "SELLER_PAYOUT" ? SimTransferMappingHelper.CalculatePlatformFee(amount, PlatformFeePercent) : 0;
                var before = recipient.AvailableBalance;
                var journal = r.Action == "SELLER_PAYOUT"
                    ? await ledger.PostEscrowReleaseAsync(recipient.Id, amount, fee, escrow.Id, ct)
                    : await ledger.PostEscrowRefundAsync(recipient.Id, amount, escrow.Id, ct);
                escrow.EscrowStatus = r.Action == "SELLER_PAYOUT" ? EscrowStatus.RELEASED : EscrowStatus.REFUNDED;
                if (r.Action == "SELLER_PAYOUT") escrow.ReleasedAt = now; else escrow.RefundedAt = now;
                db.AuctionTransactions.Add(new() { Id = Guid.NewGuid(), WalletId = recipient.Id, AuctionId = trade.AuctionId,
                    EscrowId = escrow.Id, LedgerJournalId = journal.Id, JournalCode = journal.JournalCode,
                    Amount = amount - fee, BalanceBefore = before, BalanceAfter = recipient.AvailableBalance,
                    AuctionTransactionType = r.Action == "SELLER_PAYOUT" ? AuctionTransactionType.SELLER_PAYOUT : AuctionTransactionType.ESCROW_REFUNDED,
                    TransactionStatus = TransactionStatus.COMPLETED, CreatedAt = now, CompletedAt = now });
                // Flush within this SAME transaction so a subsequent deposit journal sees the new chain head.
                await db.SaveChangesAsync(ct);
                var sellerWallet = await db.Wallets.SingleOrDefaultAsync(x => x.UserAccountId == trade.SellerId, ct);
                await deposits.TryReleaseSellerListingDepositAsync(db, ledger, sellerWallet, trade.AuctionId,
                    trade.Auction?.AuctionRule?.SellerDepositAmount ?? 0, now, ct);
                if (r.Action == "SELLER_PAYOUT")
                {
                    trade.TradeTransactionStatus = TradeTransactionStatus.Completed; trade.CompletedAt = now;
                    trade.SimTransfer!.SimTransferStatus = SimTransferStatus.COMPLETED;
                    trade.TransferContract!.ContractStatus = ContractStatus.COMPLETED;
                    foreach (var old in activeOwnerships.Where(x => x.UserAccountId != trade.BuyerId)) old.OwnershipStatus = OwnershipStatus.ENDED;
                    var existingBuyerOwnership = activeOwnerships.FirstOrDefault(x => x.UserAccountId == trade.BuyerId);
                    if (existingBuyerOwnership == null)
                    {
                        var ownership = new SimOwnership { Id = Guid.NewGuid(), SimNumberId = trade.SimNumberId, UserAccountId = trade.BuyerId,
                            OwnershipStatus = OwnershipStatus.ACTIVE, AcquistionType = AcquistionType.AUCTION_TRANSFER };
                        db.SimOwnerships.Add(ownership);
                        db.SimVerifications.Add(new() { Id = Guid.NewGuid(), SimOwnershipId = ownership.Id,
                            VerificationStatus = VerificationStatus.VERIFIED, VerificationMethod = "DISPUTE_ADMIN_CONFIRMED", RequestedAt = now, VerifiedAt = now });
                    }
                    else
                    {
                        existingBuyerOwnership.OwnershipStatus = OwnershipStatus.ACTIVE;
                        existingBuyerOwnership.AcquistionType = AcquistionType.AUCTION_TRANSFER;
                        var hasVerified = await db.SimVerifications.AnyAsync(
                            v => v.SimOwnershipId == existingBuyerOwnership.Id && v.VerificationStatus == VerificationStatus.VERIFIED, ct);
                        if (!hasVerified)
                        {
                            db.SimVerifications.Add(new() { Id = Guid.NewGuid(), SimOwnershipId = existingBuyerOwnership.Id,
                                VerificationStatus = VerificationStatus.VERIFIED, VerificationMethod = "DISPUTE_ADMIN_CONFIRMED", RequestedAt = now, VerifiedAt = now });
                        }
                    }
                    if (trade.SimNumber != null && trade.SimNumber.SimStatus != SimStatus.SUSPENDED)
                    {
                        var hasOtherActiveAuction = await db.Auctions.AnyAsync(
                            a => a.SimNumberId == trade.SimNumberId
                                 && (a.AuctionStatus == AuctionStatus.DRAFT || a.AuctionStatus == AuctionStatus.SCHEDULE || a.AuctionStatus == AuctionStatus.ACTIVE), ct);
                        var hasOtherActiveTradeOrHold = await db.TradeTransactions.AnyAsync(
                            other => other.SimNumberId == trade.SimNumberId && other.Id != trade.Id
                                     && (other.TradeTransactionStatus == TradeTransactionStatus.PendingEscrow
                                         || other.TradeTransactionStatus == TradeTransactionStatus.PendingSignature
                                         || other.TradeTransactionStatus == TradeTransactionStatus.PendingTransfer
                                         || other.TradeTransactionStatus == TradeTransactionStatus.Disputed), ct)
                            || await db.TradeDisputeHolds.AnyAsync(
                                hold => hold.ReleasedAtUtc == null && hold.TradeId != trade.Id
                                        && db.TradeTransactions.Any(other => other.Id == hold.TradeId && other.SimNumberId == trade.SimNumberId), ct);

                        if (!hasOtherActiveAuction && !hasOtherActiveTradeOrHold)
                        {
                            trade.SimNumber.SimStatus = SimStatus.AVAILABLE;
                        }
                    }
                    db.TransferProofOutboxMessages.Add(new() { Id = Guid.NewGuid(), TradeId = trade.Id,
                        DeduplicationKey = $"TRADE_COMPLETE_SIDE_EFFECTS:{trade.Id:N}", MessageType = "TRADE_COMPLETE_POST_COMMIT", CreatedAtUtc = now,
                        PayloadJson = JsonSerializer.Serialize(new { source = "DISPUTE_SETTLEMENT", escrowAmount = amount, platformFeeAmount = fee, netSellerPayout = amount - fee }) });
                }
                else
                {
                    trade.TradeTransactionStatus = TradeTransactionStatus.Cancelled_ByAdmin; trade.CancelledAt = now; trade.CancelledReason = reason;
                    if (trade.SimTransfer != null) trade.SimTransfer.SimTransferStatus = SimTransferStatus.CANCELLED;
                    if (trade.SimNumber != null) trade.SimNumber.SimStatus = SimStatus.SUSPENDED;
                }
                h!.ReleasedAtUtc = now; h.ReleasedByUserId = Actor; h.ReleaseReason = reason; h.Version++;
                t.Version++; t.UpdatedDate = now; t.UpdatedBy = Actor.ToString();
                var settlement = new DisputeFinancialSettlement { Id = Guid.NewGuid(), TicketId = ticketId, TradeId = trade.Id,
                    EscrowId = escrow.Id, ActorUserId = Actor, RequestId = r.RequestId, RequestHash = hash, Action = r.Action, Reason = reason,
                    RecipientUserId = recipientId, RecipientWalletId = recipient.Id, EscrowAmount = amount, PlatformFeeAmount = fee,
                    RecipientAmount = amount - fee, LedgerJournalId = journal.Id, JournalCode = journal.JournalCode, SettledAtUtc = now,
                    TransferCompletedConfirmed = r.TransferCompletedConfirmed, TransferNotCompletedConfirmed = r.TransferNotCompletedConfirmed };
                db.DisputeFinancialSettlements.Add(settlement);
                var name = await db.UserAccounts.Where(x => x.Id == Actor).Select(x => x.UserProfile != null ? x.UserProfile.FullName : x.UserName).SingleAsync(ct) ?? "Quản trị viên";
                db.DisputeEvents.Add(new() { Id = Guid.NewGuid(), TicketId = ticketId, ActorUserId = Actor,
                    ActorDisplayName = name.Length > 200 ? name[..200] : name, Action = "FINANCIALLY_SETTLED", Reason = reason,
                    FromStatus = t.Status.ToString(), ToStatus = t.Status.ToString(), TicketVersion = t.Version, OccurredAtUtc = now, RequestId = r.RequestId });
                db.DisputeOutboxMessages.Add(new() { Id = Guid.NewGuid(), TicketId = ticketId, Action = "SETTLED", CreatedAtUtc = now,
                    AvailableAtUtc = now, PayloadJson = JsonSerializer.Serialize(new { outcome = t.Status.ToString(), summary = t.AdminResolutionNotes,
                        resolvedAt = t.ResolvedAt, settlement = DisputeFinancialMapping.Map(settlement) }, JsonOptions) });
                await db.SaveChangesAsync(ct);
                if (tx != null) await tx.CommitAsync(ct);

                walletsToSyncRedis.Add((recipientId, recipient.AvailableBalance, recipient.LockedBalance));
                if (sellerWallet != null && sellerWallet.UserAccountId != recipientId)
                {
                    walletsToSyncRedis.Add((sellerWallet.UserAccountId, sellerWallet.AvailableBalance, sellerWallet.LockedBalance));
                }
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException {
                SqlState: "23505", ConstraintName: "ix_dispute_financial_settlements_actor_user_id_request_id" })
            {
                if (tx != null) await tx.RollbackAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
                throw new DisputeStateConflictException("Mã yêu cầu xử lý tiền đã được dùng cho hồ sơ khác.", new { ticketId }, "DISPUTE_SETTLEMENT_REQUEST_REUSED");
            }
            catch { if (tx != null) await tx.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
            finally { db.DisputeSettlementTradeId = null; if (!db.Database.IsRelational()) TestGate.Release(); }
        });
        if (redisCache != null)
        {
            foreach (var (uid, available, locked) in walletsToSyncRedis)
            {
                await redisCache.SyncWalletBalanceAsync(uid, available, locked, ct);
            }
        }
        db.ChangeTracker.Clear();
        return await workflow.DetailAsync(ticketId, true, ct);
    }
}
