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

    public AuctionPreWarmAndStartJobHandler(
        TrustSimDbContext context,
        IAuctionRealtimeNotifier realtimeNotifier,
        ILedgerService ledgerService,
        IAuctionDelayQueueService delayQueue,
        SellerListingDepositHelper depositHelper,
        ILogger<AuctionPreWarmAndStartJobHandler> logger,
        IRedisAuctionCacheService? redisCache = null,
        INotificationService? notificationService = null)
    {
        _context = context;
        _realtimeNotifier = realtimeNotifier;
        _ledgerService = ledgerService;
        _delayQueue = delayQueue;
        _depositHelper = depositHelper;
        _logger = logger;
        _redisCache = redisCache;
        _notificationService = notificationService;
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

        // KIỂM TRA 1: SỐ LƯỢNG NGƯỜI ĐẶT CỌC HỢP LỆ KHÔNG ĐẠT NGƯỠNG MỞ PHIÊN (1 HOẶC 2) -> HỦY & HOÀN CỌC
        var requiredMin = AuctionActivationHelper.GetRequiredMinimumParticipants(auction);
        var validParticipants = AuctionActivationHelper.CountValidDepositedParticipants(auction);
        if (validParticipants < requiredMin)
        {
            await CancelAuctionInsufficientParticipantsAsync(auction, validParticipants, requiredMin, now, cancellationToken);
            return;
        }

        // Bật nhanh trạng thái SCHEDULE -> ACTIVE trên Redis RAM (<1ms) nếu đã được Pre-Warm trước 5 giây
        var activatedInCache = _redisCache != null && await _redisCache.ActivateAuctionInCacheAsync(auctionId, cancellationToken);

        AuctionActivationHelper.ActivateAndFreezeWallets(auction);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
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

        if (_redisCache != null && !activatedInCache)
        {
            await _redisCache.WarmUpAuctionAsync(auction, cancellationToken);
        }

        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            auction.Id,
            AuctionStatus.ACTIVE.ToString(),
            null,
            auction.CurrentPrice,
            cancellationToken);

        _logger.LogInformation("[LiveAuctionWorker] 🟢 Phiên '{Code}' (ID: {Id}) đã mở phòng LIVE (ACTIVE) với {Count} người tham gia.",
            auction.AuctionCode, auction.Id, validParticipants);

        var nextJob = AuctionActivationHelper.BuildPostStartJob(auction);
        if (nextJob != null)
        {
            await _delayQueue.EnqueueJobAsync(nextJob, cancellationToken);
        }
    }

    private async Task CancelAuctionInsufficientParticipantsAsync(
        AuctionEntity auction,
        int validParticipants,
        int requiredMin,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // Bảo vệ idempotent: nếu đã có kết quả hủy trước đó thì không hoàn tiền lần hai
        var existingResult = await _context.AuctionResults
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.AuctionId == auction.Id, cancellationToken);
        if (existingResult != null)
        {
            return;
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
        var refundedParticipants = new List<(Guid UserId, decimal Amount)>();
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
                wallet.WalletStatus = WalletStatus.ACTIVE;
                wallet.LockVersion++;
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

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Worker khác hoặc kích hoạt đồng thời đã xử lý trước đó -> bỏ qua an toàn, không hoàn tiền trùng
            return;
        }

        if (_redisCache != null)
        {
            await _redisCache.InvalidateAuctionCacheAsync(auction.Id, cancellationToken);
        }

        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            auction.Id,
            AuctionStatus.END.ToString(),
            null,
            auction.StartingPrice,
            cancellationToken);

        await _realtimeNotifier.NotifyAuctionFailedAsync(
            auction.Id,
            reason,
            cancellationToken);

        if (_notificationService != null)
        {
            await _notificationService.SendNotificationAsync(
                userId: auction.AuthorId,
                type: NotificationType.AUCTION_FAILED,
                title: $"Phiên đấu giá SIM {auction.SimNumber?.PhoneNumber} bị hủy",
                content: $"Phiên đấu giá {auction.AuctionCode}: {reason} SIM đã được chuyển về trạng thái Sẵn sàng.",
                referenceType: "Auction",
                referenceId: auction.Id,
                sendEmail: true,
                cancellationToken: cancellationToken);

            foreach (var (userId, amount) in refundedParticipants)
            {
                await _notificationService.SendNotificationAsync(
                    userId: userId,
                    type: NotificationType.AUCTION_DEPOSIT_REFUNDED,
                    title: $"Hoàn tiền cọc phiên {auction.AuctionCode}",
                    content: $"Phiên đấu giá SIM {auction.SimNumber?.PhoneNumber} bị hủy do không đủ tối thiểu {requiredMin} người đặt cọc hợp lệ. Tiền cọc {amount:N0} VNĐ đã được hoàn trả về ví của bạn.",
                    referenceType: "Auction",
                    referenceId: auction.Id,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }
        }

        _logger.LogInformation(
            "[LiveAuctionWorker] ⛔ Phiên '{Code}' (ID: {Id}) bị hủy do không đủ người tham gia ({Valid}/{Required}). Đã hoàn cọc cho {RefundCount} người.",
            auction.AuctionCode, auction.Id, validParticipants, requiredMin, refundedParticipants.Count);
    }
}
