using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.Helpers;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;

/// <summary>
/// Xử lý pha Pre-Warm (StartAt - 5s) và kích hoạt mở phiên (AUCTION_START) với độ trễ tối thiểu.
/// Tự động hủy và hoàn cọc an toàn (idempotent) nếu không đạt số lượng người tham gia tối thiểu.
/// </summary>
public sealed class AuctionPreWarmAndStartJobHandler : IAuctionDelayJobHandler
{
    private readonly TrustSimDbContext _context;
    private readonly IAuctionRealtimeNotifier _realtimeNotifier;
    private readonly ILedgerService _ledgerService;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly SellerListingDepositHelper _depositHelper;
    private readonly ILogger<AuctionPreWarmAndStartJobHandler> _logger;
    private readonly IRedisAuctionCacheService? _redisCache;
    private readonly INotificationService? _notificationService;
    private readonly IAuctionSettlementScopeFactory? _settlementScopes;

    public AuctionPreWarmAndStartJobHandler(
        TrustSimDbContext context,
        IAuctionRealtimeNotifier realtimeNotifier,
        ILedgerService ledgerService,
        IAuctionDelayQueueService delayQueue,
        SellerListingDepositHelper depositHelper,
        ILogger<AuctionPreWarmAndStartJobHandler> logger,
        IRedisAuctionCacheService? redisCache = null,
        INotificationService? notificationService = null,
        IAuctionSettlementScopeFactory? settlementScopes = null)
    {
        _context = context;
        _realtimeNotifier = realtimeNotifier;
        _ledgerService = ledgerService;
        _delayQueue = delayQueue;
        _depositHelper = depositHelper;
        _logger = logger;
        _redisCache = redisCache;
        _notificationService = notificationService;
        _settlementScopes = settlementScopes;
    }

    public bool CanHandle(string jobType)
        => jobType == AuctionDelayJobTypes.AUCTION_PRE_WARM || jobType == AuctionDelayJobTypes.AUCTION_START;

    public Task HandleAsync(AuctionDelayJob job, CancellationToken cancellationToken)
        => job.JobType == AuctionDelayJobTypes.AUCTION_PRE_WARM
            ? HandlePreWarmAsync(job.AuctionId, cancellationToken)
            : HandleAuctionStartAsync(job.AuctionId, cancellationToken);

    private async Task HandlePreWarmAsync(Guid auctionId, CancellationToken cancellationToken)
    {
        if (_redisCache == null) return;

        var auction = await _context.Auctions
            .AsNoTracking()
            .Include(a => a.AuctionRule)
            .Include(a => a.Participants)
                .ThenInclude(p => p.Deposits)
            .Include(a => a.Participants)
                .ThenInclude(p => p.UserAccount)
                    .ThenInclude(u => u!.Wallet)
            .Include(a => a.Bids)
            .FirstOrDefaultAsync(a => a.Id == auctionId, cancellationToken);

        if (auction == null || auction.AuctionStatus != AuctionStatus.SCHEDULE)
        {
            return;
        }

        if (!AuctionActivationHelper.HasSufficientParticipantsToStart(auction))
        {
            return;
        }

        await _redisCache.WarmUpAuctionAsync(auction, cancellationToken);
    }

    private async Task HandleAuctionStartAsync(Guid auctionId, CancellationToken cancellationToken)
    {
        var isActivated = false;
        var isCancelledInsufficient = false;
        AuctionEntity? warmUpAuctionSnapshot = null;
        string auctionCode = string.Empty;
        string? phoneNumber = null;
        Guid authorId = Guid.Empty;
        decimal currentPrice = 0m;
        decimal startingPrice = 0m;
        int validParticipants = 0;
        int requiredMin = 0;
        string cancelReason = string.Empty;
        var refundedParticipants = new List<(Guid UserId, decimal Amount)>();
        AuctionDelayJob? nextJob = null;

        await using (var scope = await _settlementScopes.BeginOptionalAsync(auctionId, cancellationToken))
        {
            var auction = await _context.Auctions
                .Include(a => a.AuctionRule)
                .Include(a => a.SimNumber)
                .Include(a => a.Participants)
                    .ThenInclude(p => p.Deposits)
                .Include(a => a.Participants)
                    .ThenInclude(p => p.UserAccount)
                        .ThenInclude(u => u!.Wallet)
                .FirstOrDefaultAsync(a => a.Id == auctionId, cancellationToken);

            if (auction == null || auction.AuctionStatus != AuctionStatus.SCHEDULE)
            {
                return;
            }

            var now = DateTime.UtcNow;
            auctionCode = auction.AuctionCode;
            phoneNumber = auction.SimNumber?.PhoneNumber;
            authorId = auction.AuthorId;
            startingPrice = auction.StartingPrice;

            // KIỂM TRA 1: SỐ LƯỢNG NGƯỜI ĐẶT CỌC HỢP LỆ KHÔNG ĐẠT NGƯỠNG MỞ PHIÊN (1 HOẶC 2) -> HỦY & HOÀN CỌC
            requiredMin = AuctionActivationHelper.GetRequiredMinimumParticipants(auction);
            validParticipants = AuctionActivationHelper.CountValidDepositedParticipants(auction);
            if (validParticipants < requiredMin)
            {
                var cancelOutcome = await PrepareCancelAuctionInsufficientParticipantsAsync(
                    auction, validParticipants, requiredMin, now, cancellationToken);
                if (!cancelOutcome.ShouldPersist)
                {
                    return;
                }

                try
                {
                    await _context.SaveChangesAsync(cancellationToken);
                    if (scope != null) await scope.CommitAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Worker khác hoặc kích hoạt đồng thời đã xử lý trước đó -> bỏ qua an toàn, không hoàn tiền trùng
                    return;
                }

                isCancelledInsufficient = true;
                cancelReason = cancelOutcome.Reason;
                refundedParticipants = cancelOutcome.RefundedParticipants;
            }
            else
            {
                AuctionActivationHelper.ActivateAndFreezeWallets(auction);

                try
                {
                    await _context.SaveChangesAsync(cancellationToken);
                    if (scope != null) await scope.CommitAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Trường hợp luồng JIT đặt giá vừa kịp chuyển sang ACTIVE trước vài mili-giây
                    var reloaded = await _context.Auctions.AsNoTracking().FirstOrDefaultAsync(a => a.Id == auctionId, cancellationToken);
                    if (reloaded?.AuctionStatus == AuctionStatus.ACTIVE)
                    {
                        return;
                    }

                    throw;
                }

                isActivated = true;
                warmUpAuctionSnapshot = auction;
                currentPrice = auction.CurrentPrice;
                nextJob = AuctionActivationHelper.BuildPostStartJob(auction);
            }
        }

        if (isCancelledInsufficient)
        {
            await SendCancelAuctionPostCommitAsync(
                auctionId,
                auctionCode,
                phoneNumber,
                authorId,
                startingPrice,
                validParticipants,
                requiredMin,
                cancelReason,
                refundedParticipants,
                cancellationToken);
            return;
        }

        if (!isActivated) return;

        // Bật nhanh trạng thái SCHEDULE -> ACTIVE trên Redis RAM (<1ms) nếu đã được Pre-Warm trước 5 giây
        var activatedInCache = _redisCache != null && await _redisCache.ActivateAuctionInCacheAsync(auctionId, cancellationToken);
        if (_redisCache != null && !activatedInCache && warmUpAuctionSnapshot != null)
        {
            await _redisCache.WarmUpAuctionAsync(warmUpAuctionSnapshot, cancellationToken);
        }

        // Re-sync số dư khả dụng mới nhất từ DB lên Redis ngay sau khi đã commit FROZEN (chặn race condition rút tiền/tạo phiên ở T-5s..T-0s)
        if (_redisCache != null && warmUpAuctionSnapshot != null)
        {
            var participantUserIds = warmUpAuctionSnapshot.Participants
                .Select(p => p.UserAccountId)
                .Distinct()
                .ToList();
            if (participantUserIds.Count > 0)
            {
                var freshBalances = await _context.Wallets
                    .AsNoTracking()
                    .Where(w => participantUserIds.Contains(w.UserAccountId))
                    .Select(w => new { w.UserAccountId, w.AvailableBalance, w.LockedBalance })
                    .ToListAsync(cancellationToken);

                foreach (var item in freshBalances)
                {
                    await _redisCache.SyncWalletBalanceAsync(item.UserAccountId, item.AvailableBalance, item.LockedBalance, cancellationToken);
                }
            }
        }

        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            auctionId,
            AuctionStatus.ACTIVE.ToString(),
            null,
            currentPrice,
            cancellationToken);

        _logger.LogInformation("[LiveAuctionWorker] 🟢 Phiên '{Code}' (ID: {Id}) đã mở phòng LIVE (ACTIVE) với {Count} người tham gia.",
            auctionCode, auctionId, validParticipants);

        if (nextJob != null)
        {
            await _delayQueue.EnqueueJobAsync(nextJob, cancellationToken);
        }
    }

    private async Task<(bool ShouldPersist, string Reason, List<(Guid UserId, decimal Amount)> RefundedParticipants)> PrepareCancelAuctionInsufficientParticipantsAsync(
        AuctionEntity auction,
        int validParticipants,
        int requiredMin,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var refundedParticipants = new List<(Guid UserId, decimal Amount)>();

        // Bảo vệ idempotent: nếu đã có kết quả hủy trước đó thì không hoàn tiền lần hai
        var existingResult = await _context.AuctionResults
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.AuctionId == auction.Id, cancellationToken);
        if (existingResult != null)
        {
            return (false, string.Empty, refundedParticipants);
        }

        var reason = validParticipants == 0
            ? "Phiên đấu giá đã đến giờ bắt đầu nhưng không có người đăng ký tham gia đặt cọc. Phiên tự động hủy và kết thúc thất bại."
            : $"Phiên đấu giá yêu cầu tối thiểu {requiredMin} tài khoản khác nhau đặt cọc hợp lệ nhưng tại thời điểm mở phiên chỉ có {validParticipants} người tham gia. Phiên tự động hủy và hoàn cọc cho các bên.";

        auction.AuctionStatus = AuctionStatus.END;
        auction.IsActive = false;
        auction.LockVersion++;

        if (auction.SimNumber != null)
        {
            auction.SimNumber.SimStatus = SimStatus.AVAILABLE;
        }

        var failedResult = new AuctionResult
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            WinnerId = null,
            FinalPrice = auction.StartingPrice,
            AuctionResultStatus = AuctionResultStatus.FAILED,
            CancelledAt = now,
            CancelledReason = reason,
            DeterminedAt = now,
            ConfirmedAt = now
        };
        await _context.AuctionResults.AddAsync(failedResult, cancellationToken);

        // Hoàn trả cọc và mở khóa ví cho toàn bộ người tham gia có cọc đang khóa (idempotent theo DepositStatus == LOCKED)
        foreach (var participant in auction.Participants)
        {
            var lockedDeposit = participant.Deposits.FirstOrDefault(d => d.DepositStatus == DepositStatus.LOCKED);
            var wallet = participant.UserAccount?.Wallet
                ?? await _context.Wallets.FirstOrDefaultAsync(w => w.UserAccountId == participant.UserAccountId, cancellationToken);

            if (lockedDeposit != null && wallet != null && wallet.LockedBalance >= lockedDeposit.DepositAmount)
            {
                lockedDeposit.DepositStatus = DepositStatus.RELEASED;
                lockedDeposit.ReleasedAT = now;

                var relJournal = await _ledgerService.PostAuctionDepositReleaseAsync(
                    wallet.Id,
                    lockedDeposit.DepositAmount,
                    lockedDeposit.Id,
                    cancellationToken);

                var refundTx = new AuctionTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = wallet.Id,
                    AuctionId = auction.Id,
                    AuctionDeposit = lockedDeposit,
                    AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                    TransactionStatus = TransactionStatus.COMPLETED,
                    Amount = lockedDeposit.DepositAmount,
                    BalanceBefore = wallet.AvailableBalance - lockedDeposit.DepositAmount,
                    BalanceAfter = wallet.AvailableBalance,
                    LedgerJournalId = relJournal.Id,
                    JournalCode = relJournal.JournalCode,
                    CreatedAt = now,
                    CompletedAt = now
                };
                await _context.AuctionTransactions.AddAsync(refundTx, cancellationToken);
                refundedParticipants.Add((participant.UserAccountId, lockedDeposit.DepositAmount));
            }

            if (participant.Status is ParticipantStatus.REGISTERED or ParticipantStatus.DEPOSIT_PAID)
            {
                participant.Status = ParticipantStatus.REFUNDED;
            }

            if (wallet != null && wallet.WalletStatus == WalletStatus.FROZEN)
            {
                if (!await SellerListingDepositHelper.HasActiveBuyerFreezeObligationAsync(_context, participant.UserAccountId, auction.Id, cancellationToken))
                {
                    wallet.RestoreFromAuctionFreeze();
                    wallet.LockVersion++;
                }
            }
        }

        // Hoàn cọc cam kết bán cho người bán (idempotent qua SellerListingDepositHelper)
        if (auction.AuctionRule?.SellerDepositAmount > 0)
        {
            var sellerWallet = await _context.Wallets.FirstOrDefaultAsync(w => w.UserAccountId == auction.AuthorId, cancellationToken);
            await _depositHelper.TryReleaseSellerListingDepositAsync(
                _context,
                _ledgerService,
                sellerWallet,
                auction.Id,
                auction.AuctionRule.SellerDepositAmount,
                now,
                cancellationToken);
        }

        return (true, reason, refundedParticipants);
    }

    private async Task SendCancelAuctionPostCommitAsync(
        Guid auctionId,
        string auctionCode,
        string? phoneNumber,
        Guid authorId,
        decimal startingPrice,
        int validParticipants,
        int requiredMin,
        string reason,
        List<(Guid UserId, decimal Amount)> refundedParticipants,
        CancellationToken cancellationToken)
    {
        if (_redisCache != null)
        {
            await _redisCache.InvalidateAuctionCacheAsync(auctionId, cancellationToken);
        }

        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            auctionId,
            AuctionStatus.END.ToString(),
            null,
            startingPrice,
            cancellationToken);

        await _realtimeNotifier.NotifyAuctionFailedAsync(
            auctionId,
            reason,
            cancellationToken);

        if (_notificationService != null)
        {
            await _notificationService.SendNotificationAsync(
                userId: authorId,
                type: NotificationType.AUCTION_FAILED,
                title: $"Phiên đấu giá SIM {phoneNumber} bị hủy",
                content: $"Phiên đấu giá {auctionCode}: {reason} SIM đã được chuyển về trạng thái Sẵn sàng.",
                referenceType: "Auction",
                referenceId: auctionId,
                sendEmail: true,
                cancellationToken: cancellationToken);

            foreach (var (userId, amount) in refundedParticipants)
            {
                await _notificationService.SendNotificationAsync(
                    userId: userId,
                    type: NotificationType.AUCTION_DEPOSIT_REFUNDED,
                    title: $"Hoàn tiền cọc phiên {auctionCode}",
                    content: $"Phiên đấu giá SIM {phoneNumber} bị hủy do không đủ tối thiểu {requiredMin} người đặt cọc hợp lệ. Tiền cọc {amount:N0} VNĐ đã được hoàn trả về ví của bạn.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }
        }

        _logger.LogInformation(
            "[LiveAuctionWorker] ⛔ Phiên '{Code}' (ID: {Id}) bị hủy do không đủ người tham gia ({Valid}/{Required}). Đã hoàn cọc cho {RefundCount} người.",
            auctionCode, auctionId, validParticipants, requiredMin, refundedParticipants.Count);
    }
}
