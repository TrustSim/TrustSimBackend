using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;

/// <summary>
/// Xử lý các mốc quá hạn thanh toán sau phiên: PAYMENT_DEADLINE, RUNNER_UP_DEADLINE, SELLER_DECISION_DEADLINE.
/// </summary>
public sealed class SettlementDeadlineJobHandler : IAuctionDelayJobHandler
{
    private readonly TrustSimDbContext _context;
    private readonly IAuctionRealtimeNotifier _realtimeNotifier;
    private readonly ILedgerService _ledgerService;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly SellerListingDepositHelper _depositHelper;
    private readonly ILogger<SettlementDeadlineJobHandler> _logger;
    private readonly AuctionDefaultSettings _auctionDefaults;
    private readonly INotificationService? _notificationService;
    private readonly IAuctionSettlementScopeFactory? _settlementScopes;

    public SettlementDeadlineJobHandler(
        TrustSimDbContext context,
        IAuctionRealtimeNotifier realtimeNotifier,
        ILedgerService ledgerService,
        IAuctionDelayQueueService delayQueue,
        SellerListingDepositHelper depositHelper,
        ILogger<SettlementDeadlineJobHandler> logger,
        IOptions<AuctionDefaultSettings> auctionDefaultOptions,
        INotificationService? notificationService = null,
        IAuctionSettlementScopeFactory? settlementScopes = null)
    {
        _context = context;
        _realtimeNotifier = realtimeNotifier;
        _ledgerService = ledgerService;
        _delayQueue = delayQueue;
        _depositHelper = depositHelper;
        _logger = logger;
        _auctionDefaults = auctionDefaultOptions.Value;
        _notificationService = notificationService;
        _settlementScopes = settlementScopes;
    }

    public bool CanHandle(string jobType)
        => jobType == AuctionDelayJobTypes.PAYMENT_DEADLINE
        || jobType == AuctionDelayJobTypes.RUNNER_UP_DEADLINE
        || jobType == AuctionDelayJobTypes.SELLER_DECISION_DEADLINE;

    public Task HandleAsync(AuctionDelayJob job, CancellationToken cancellationToken) => job.JobType switch
    {
        AuctionDelayJobTypes.PAYMENT_DEADLINE => HandlePaymentDeadlineAsync(job.AuctionId, cancellationToken),
        AuctionDelayJobTypes.RUNNER_UP_DEADLINE => HandleRunnerUpDeadlineAsync(job.AuctionId, cancellationToken),
        AuctionDelayJobTypes.SELLER_DECISION_DEADLINE => HandleSellerDecisionDeadlineAsync(job.AuctionId, cancellationToken),
        _ => Task.CompletedTask
    };

    private async Task HandlePaymentDeadlineAsync(Guid auctionId, CancellationToken cancellationToken)
    {
        Guid? forfeitWinnerUserId = null;
        decimal totalDepositAmount = 0m;
        decimal compensationAmount = 0m;
        Guid authorId = Guid.Empty;
        string auctionCode = string.Empty;
        string? phoneNumber = null;
        Guid? runnerUpParticipantId = null;
        Guid? runnerUpUserId = null;
        decimal? runnerUpFinalPrice = null;
        string? cancelledReason = null;
        DateTime? nextDeadline = null;
        bool isFailedOutcome = false;
        bool isSellerConfirmationOutcome = false;
        bool hasCommitted = false;

        await using (var scope = await _settlementScopes.BeginOptionalAsync(auctionId, cancellationToken))
        {
            var result = await _context.AuctionResults
                .Include(r => r.Auction)
                    .ThenInclude(a => a!.AuctionRule)
                .Include(r => r.Auction)
                    .ThenInclude(a => a!.SimNumber)
                .Include(r => r.Winner)
                    .ThenInclude(w => w!.Deposits)
                .Include(r => r.Winner)
                    .ThenInclude(w => w!.UserAccount)
                        .ThenInclude(u => u!.Wallet)
                .Include(r => r.RunnerUpParticipant)
                    .ThenInclude(p => p!.UserAccount)
                .FirstOrDefaultAsync(r => r.AuctionId == auctionId, cancellationToken);

            if (result == null || result.AuctionResultStatus != AuctionResultStatus.PENDING_PAYMENT)
                return;

            var auction = result.Auction;
            if (auction == null) return;

            var now = DateTime.UtcNow;
            var lockedDeposits = result.Winner?.Deposits
                .Where(d => d.DepositStatus == DepositStatus.LOCKED)
                .ToList() ?? new List<AuctionDeposit>();

            totalDepositAmount = lockedDeposits.Sum(d => d.DepositAmount);
            authorId = auction.AuthorId;
            auctionCode = auction.AuctionCode;
            phoneNumber = auction.SimNumber?.PhoneNumber;
            runnerUpParticipantId = result.RunnerUpParticipantId;
            runnerUpUserId = result.RunnerUpParticipant?.UserAccountId;
            runnerUpFinalPrice = result.RunnerUpFinalPrice;

            if (result.Winner != null)
            {
                result.Winner.Status = ParticipantStatus.DEFAULTED;
                forfeitWinnerUserId = result.Winner.UserAccountId;
                var winnerWallet = result.Winner.UserAccount?.Wallet;
                var sellerWallet = await _context.Wallets.FirstOrDefaultAsync(w => w.UserAccountId == auction.AuthorId, cancellationToken);

                if (lockedDeposits.Count > 0 && winnerWallet != null && sellerWallet != null)
                {
                    compensationAmount = Math.Round(totalDepositAmount * _auctionDefaults.SellerCompensationRate, 2);
                    result.SellerCompensationAmount = compensationAmount;
                    var primaryDepositId = lockedDeposits.First().Id;

                    var forfeitJournal = await _ledgerService.PostAuctionDepositForfeitedWithCompensationAsync(
                        winnerWallet.Id,
                        sellerWallet.Id,
                        totalDepositAmount,
                        primaryDepositId,
                        auction.Id,
                        cancellationToken);

                    foreach (var dep in lockedDeposits)
                    {
                        dep.DepositStatus = DepositStatus.FORFEITED;
                        dep.ForfeitedAt = now;
                        dep.ForfeitedReason = "Quá hạn thanh toán tiền mua SIM đấu giá (Bùng cọc).";

                        var forfeitureTx = new AuctionTransaction
                        {
                            Id = Guid.NewGuid(),
                            WalletId = winnerWallet.Id,
                            AuctionId = result.AuctionId,
                            AuctionDeposit = dep,
                            AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_FORFEITED,
                            TransactionStatus = TransactionStatus.COMPLETED,
                            Amount = dep.DepositAmount,
                            BalanceBefore = winnerWallet.AvailableBalance,
                            BalanceAfter = winnerWallet.AvailableBalance,
                            LedgerJournalId = forfeitJournal.Id,
                            JournalCode = forfeitJournal.JournalCode,
                            CreatedAt = now,
                            CompletedAt = now
                        };
                        await _context.AuctionTransactions.AddAsync(forfeitureTx, cancellationToken);
                    }

                    if (compensationAmount > 0 && sellerWallet != null)
                    {
                        var sellerCompTx = new AuctionTransaction
                        {
                            Id = Guid.NewGuid(),
                            WalletId = sellerWallet.Id,
                            AuctionId = result.AuctionId,
                            AuctionTransactionType = AuctionTransactionType.AUCTION_COMPENSATION,
                            TransactionStatus = TransactionStatus.COMPLETED,
                            Amount = compensationAmount,
                            BalanceBefore = sellerWallet.AvailableBalance - compensationAmount,
                            BalanceAfter = sellerWallet.AvailableBalance,
                            LedgerJournalId = forfeitJournal.Id,
                            JournalCode = forfeitJournal.JournalCode,
                            CreatedAt = now,
                            CompletedAt = now
                        };
                        await _context.AuctionTransactions.AddAsync(sellerCompTx, cancellationToken);
                    }

                    _logger.LogInformation(
                        "[PostAuctionWorker] ⚠️ Tịch thu toàn bộ cọc {Total:N0} VNĐ ({Count} khoản cọc) của Winner {User}. Đền bù Seller {Comp:N0} VNĐ",
                        totalDepositAmount, lockedDeposits.Count, result.Winner?.UserAccount?.UserName, compensationAmount);
                }

                var winningBid = await _context.Bids.FirstOrDefaultAsync(
                    b => b.AuctionId == result.AuctionId && b.ParticipantId == result.WinnerId && b.Status == BidStatus.WINNING,
                    cancellationToken);
                if (winningBid != null)
                {
                    winningBid.Status = BidStatus.REJECTED;
                }

                // Mở đóng băng cho Winner cũ khi chuyển sang DEFAULTED (chỉ khi không có nghĩa vụ mua phiên khác và không đụng LOCKED/[ADMIN_FREEZE])
                if (winnerWallet != null
                    && forfeitWinnerUserId.HasValue
                    && !await SellerListingDepositHelper.HasActiveBuyerFreezeObligationAsync(_context, forfeitWinnerUserId.Value, auction.Id, cancellationToken))
                {
                    winnerWallet.RestoreFromAuctionFreeze();
                }
            }

            var rule = auction.AuctionRule;
            var minUniqueBidders = rule?.MinimumUniqueBiddersForRunnerUp ?? _auctionDefaults.MinimumUniqueBiddersForRunnerUp;
            var maxGapRatio = rule?.MaxPriceGapRatioForRunnerUp ?? _auctionDefaults.MaxPriceGapRatioForRunnerUp;
            var requireSellerApproval = rule?.RequireSellerApprovalForRunnerUp ?? true;

            var bids = await _context.Bids.Where(b => b.AuctionId == auction.Id).ToListAsync(cancellationToken);
            var uniqueBiddersCount = bids.Select(b => b.ParticipantId).Distinct().Count();
            result.UniqueBiddersCount = uniqueBiddersCount;

            bool isShieldingDetected = false;
            string failureReason = string.Empty;

            bool canOfferRunnerUp = result.WinType != AuctionWinType.RUNNER_UP_TAKEOVER
                && result.RunnerUpParticipantId.HasValue
                && result.RunnerUpParticipantId != result.WinnerId
                && result.RunnerUpFinalPrice.HasValue
                && result.RunnerUpFinalPrice.Value > 0;

            if (canOfferRunnerUp)
            {
                var gapRatio = result.FinalPrice / result.RunnerUpFinalPrice!.Value;
                result.PriceGapRatio = Math.Round(gapRatio, 2);

                if (uniqueBiddersCount < minUniqueBidders)
                {
                    isShieldingDetected = true;
                    failureReason = $"Không đủ số lượng người đặt giá độc lập (chỉ có {uniqueBiddersCount} người tham gia).";
                }
                else if (gapRatio > maxGapRatio)
                {
                    isShieldingDetected = true;
                    failureReason = $"Phát hiện dấu hiệu Lá chắn giá: Tỷ lệ chênh lệch giá ({gapRatio:F2}x) > {maxGapRatio:F2}x.";
                }
                else
                {
                    var ruUserId = runnerUpUserId
                        ?? await _context.AuctionParticipants
                            .Where(p => p.Id == result.RunnerUpParticipantId!.Value)
                            .Select(p => (Guid?)p.UserAccountId)
                            .FirstOrDefaultAsync(cancellationToken);
                    if (!ruUserId.HasValue)
                    {
                        canOfferRunnerUp = false;
                        failureReason = "Không tìm thấy thông tin Người về nhì hợp lệ.";
                    }
                    else
                    {
                        var runnerUpWallet = await _context.Wallets
                            .AsNoTracking()
                            .FirstOrDefaultAsync(w => w.UserAccountId == ruUserId.Value, cancellationToken);
                        var runnerUpBusy = await SellerListingDepositHelper.HasActiveBuyerCommitmentAsync(
                            _context,
                            ruUserId.Value,
                            auction.Id,
                            cancellationToken);
                        if (runnerUpWallet == null || runnerUpWallet.WalletStatus != WalletStatus.ACTIVE || runnerUpBusy)
                        {
                            canOfferRunnerUp = false;
                            failureReason = "Á quân hiện đang tham gia phiên đấu giá khác hoặc ví không ở trạng thái ACTIVE nên không đủ điều kiện mời mua.";
                        }
                    }
                }
            }
            else
            {
                failureReason = result.WinType == AuctionWinType.RUNNER_UP_TAKEOVER
                    ? "Người về nhì đã chấp nhận quyền mua nhưng quá hạn thanh toán tiền mua SIM."
                    : "Phiên đấu giá không có Người về nhì hợp lệ.";
            }

            if (isShieldingDetected || !canOfferRunnerUp)
            {
                isFailedOutcome = true;
                result.WinnerId = null;
                result.WinType = AuctionWinType.NONE;
                result.AuctionResultStatus = isShieldingDetected ? AuctionResultStatus.INVALIDATED_SHIELDING : AuctionResultStatus.FAILED;
                result.CancelledAt = now;
                result.CancelledReason = !string.IsNullOrWhiteSpace(failureReason)
                    ? failureReason
                    : "Người thắng quá hạn thanh toán và không có Người về nhì.";
                cancelledReason = result.CancelledReason;

                if (auction.SimNumber != null)
                {
                    auction.SimNumber.SimStatus = SimStatus.AVAILABLE;
                }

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
            }
            else
            {
                var graceMinutes = SellerListingDepositHelper.ResolvePaymentGraceMinutes(rule, _auctionDefaults.DefaultPaymentGracePeriodHours);
                var deadline = now.AddMinutes(graceMinutes);
                nextDeadline = deadline;

                if (requireSellerApproval)
                {
                    isSellerConfirmationOutcome = true;
                    result.WinnerId = null;
                    result.WinType = AuctionWinType.NONE;
                    result.AuctionResultStatus = AuctionResultStatus.PENDING_SELLER_CONFIRMATION;
                    result.SellerDecisionDeadline = deadline;
                }
                else
                {
                    result.WinnerId = null;
                    result.WinType = AuctionWinType.NONE;
                    result.AuctionResultStatus = AuctionResultStatus.RUNNER_UP_PENDING;
                    result.IsRunnerUpOffered = true;
                    result.RunnerUpPaymentDeadline = deadline;
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            if (scope != null) await scope.CommitAsync(cancellationToken);
            hasCommitted = true;
        }

        if (!hasCommitted) return;

        if (_notificationService != null && forfeitWinnerUserId.HasValue)
        {
            await _notificationService.SendNotificationAsync(
                userId: forfeitWinnerUserId.Value,
                type: NotificationType.AUCTION_DEPOSIT_FORFEITED,
                title: $"⚠️ Tịch thu tiền cọc phiên {auctionCode}",
                content: $"Bạn đã quá hạn thanh toán tiền mua SIM {phoneNumber}. Tổng tiền cọc {totalDepositAmount:N0} VNĐ đã bị tịch thu theo quy chế.",
                referenceType: "Auction",
                referenceId: auctionId,
                sendEmail: true,
                cancellationToken: cancellationToken);
        }

        if (isFailedOutcome)
        {
            if (_notificationService != null && compensationAmount > 0)
            {
                await _notificationService.SendNotificationAsync(
                    userId: authorId,
                    type: NotificationType.AUCTION_FAILED,
                    title: $"💰 Nhận đền bù {compensationAmount:N0}đ phiên {auctionCode}",
                    content: $"Người thắng phiên {auctionCode} đã quá hạn thanh toán. Bạn đã nhận {compensationAmount:N0} VNĐ (50% tiền cọc) vào ví. Phiên đấu giá kết thúc không thành công.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }

            await _realtimeNotifier.NotifyAuctionFailedAsync(auctionId, cancelledReason ?? string.Empty, cancellationToken);
            return;
        }

        if (isSellerConfirmationOutcome)
        {
            await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
            {
                AuctionId = auctionId,
                JobType = AuctionDelayJobTypes.SELLER_DECISION_DEADLINE,
                ExecuteAt = nextDeadline!.Value
            }, cancellationToken);

            if (_notificationService != null)
            {
                await _notificationService.SendNotificationAsync(
                    userId: authorId,
                    type: NotificationType.AUCTION_SELLER_CONFIRMATION_REQUIRED,
                    title: $"💰 Nhận đền bù {compensationAmount:N0}đ & Xác nhận bán cho Á quân",
                    content: $"Winner phiên {auctionCode} đã quá hạn thanh toán. Bạn đã nhận {compensationAmount:N0} VNĐ vào ví. Á quân trả giá {runnerUpFinalPrice:N0} VNĐ. Bạn có đồng ý bán cho Á quân không?",
                    actionUrl: $"/seller/auctions/{auctionId}/confirm-runner-up",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    metadata: new { compensation = compensationAmount, runnerUpPrice = runnerUpFinalPrice, deadline = nextDeadline!.Value },
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }

            await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
                auctionId,
                AuctionResultStatus.PENDING_SELLER_CONFIRMATION.ToString(),
                runnerUpParticipantId,
                runnerUpFinalPrice,
                cancellationToken);

            return;
        }

        await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
        {
            AuctionId = auctionId,
            JobType = AuctionDelayJobTypes.RUNNER_UP_DEADLINE,
            ExecuteAt = nextDeadline!.Value
        }, cancellationToken);

        if (_notificationService != null)
        {
            if (runnerUpUserId.HasValue)
            {
                await _notificationService.SendNotificationAsync(
                    userId: runnerUpUserId.Value,
                    type: NotificationType.AUCTION_RUNNER_UP_OFFERED,
                    title: $"🎉 Chúc mừng bạn được trao quyền mua SIM {phoneNumber}!",
                    content: $"Người thắng phiên {auctionCode} đã quá hạn thanh toán. Bạn là Á quân với mức giá {runnerUpFinalPrice:N0} VNĐ. Vui lòng thanh toán trước {nextDeadline!.Value.ToVietnamTimeString("HH:mm dd/MM/yyyy")}.",
                    actionUrl: $"/auctions/{auctionId}/payment",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }

            if (compensationAmount > 0)
            {
                await _notificationService.SendNotificationAsync(
                    userId: authorId,
                    type: NotificationType.SYSTEM_ALERT,
                    title: $"💰 Nhận đền bù {compensationAmount:N0}đ & Chuyển quyền mua cho Á quân",
                    content: $"Người thắng phiên {auctionCode} đã quá hạn thanh toán. Bạn đã nhận {compensationAmount:N0} VNĐ (50% tiền cọc) vào ví. Hệ thống đang tự động trao quyền mua cho Á quân với giá {runnerUpFinalPrice:N0} VNĐ.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }
        }

        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            auctionId,
            AuctionResultStatus.RUNNER_UP_PENDING.ToString(),
            runnerUpParticipantId,
            runnerUpFinalPrice,
            cancellationToken);
    }

    private async Task HandleRunnerUpDeadlineAsync(Guid auctionId, CancellationToken cancellationToken)
    {
        Guid? runnerUpUserId = null;
        Guid? sellerId = null;
        string? auctionCode = null;
        string? phoneNumber = null;
        bool hasCommitted = false;

        await using (var scope = await _settlementScopes.BeginOptionalAsync(auctionId, cancellationToken))
        {
            var result = await _context.AuctionResults
                .Include(r => r.Auction)
                    .ThenInclude(a => a!.SimNumber)
                .Include(r => r.RunnerUpParticipant)
                .FirstOrDefaultAsync(r => r.AuctionId == auctionId, cancellationToken);

            if (result == null || result.AuctionResultStatus != AuctionResultStatus.RUNNER_UP_PENDING)
                return;

            var now = DateTime.UtcNow;
            result.WinnerId = null;
            result.WinType = AuctionWinType.NONE;
            result.AuctionResultStatus = AuctionResultStatus.FAILED;
            result.CancelledAt = now;
            result.CancelledReason = "Người về nhì không hoàn tất thanh toán trong thời hạn quy định. Phiên đấu giá kết thúc thất bại.";

            if (result.RunnerUpParticipant != null)
            {
                result.RunnerUpParticipant.Status = ParticipantStatus.LOST;
                runnerUpUserId = result.RunnerUpParticipant.UserAccountId;
            }

            if (result.Auction?.SimNumber != null)
            {
                result.Auction.SimNumber.SimStatus = SimStatus.AVAILABLE;
            }

            if (result.Auction != null)
            {
                sellerId = result.Auction.AuthorId;
                auctionCode = result.Auction.AuctionCode;
                phoneNumber = result.Auction.SimNumber?.PhoneNumber;
            }

            await _context.SaveChangesAsync(cancellationToken);
            if (scope != null) await scope.CommitAsync(cancellationToken);
            hasCommitted = true;
        }

        if (!hasCommitted) return;

        if (_notificationService != null)
        {
            if (runnerUpUserId.HasValue)
            {
                await _notificationService.SendNotificationAsync(
                    userId: runnerUpUserId.Value,
                    type: NotificationType.AUCTION_FAILED,
                    title: $"⚠️ Quá hạn thanh toán quyền mua SIM {phoneNumber}",
                    content: "Bạn đã quá hạn thanh toán theo mức giá Á quân. Quyền mua SIM đã bị hủy.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }

            if (sellerId.HasValue)
            {
                await _notificationService.SendNotificationAsync(
                    userId: sellerId.Value,
                    type: NotificationType.AUCTION_FAILED,
                    title: $"ℹ️ Phiên đấu giá {auctionCode} đã kết thúc",
                    content: $"Á quân đã quá hạn thanh toán mua SIM {phoneNumber}. Phiên đấu giá kết thúc và SIM đã trở lại trạng thái khả dụng.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }
        }

        await _realtimeNotifier.NotifyAuctionFailedAsync(auctionId, "Người về nhì không hoàn tất thanh toán trong thời hạn quy định. Phiên đấu giá kết thúc thất bại.", cancellationToken);
    }

    private async Task HandleSellerDecisionDeadlineAsync(Guid auctionId, CancellationToken cancellationToken)
    {
        Guid? runnerUpRefundUserId = null;
        decimal runnerUpRefundAmount = 0m;
        Guid? sellerId = null;
        string? auctionCode = null;
        string? phoneNumber = null;
        string? cancelledReason = null;
        bool hasCommitted = false;

        await using (var scope = await _settlementScopes.BeginOptionalAsync(auctionId, cancellationToken))
        {
            var result = await _context.AuctionResults
                .Include(r => r.Auction)
                    .ThenInclude(a => a!.SimNumber)
                .Include(r => r.Auction)
                    .ThenInclude(a => a!.AuctionRule)
                .Include(r => r.RunnerUpParticipant)
                    .ThenInclude(p => p!.Deposits)
                .Include(r => r.RunnerUpParticipant)
                    .ThenInclude(p => p!.UserAccount)
                        .ThenInclude(u => u!.Wallet)
                .FirstOrDefaultAsync(r => r.AuctionId == auctionId, cancellationToken);

            if (result == null || result.AuctionResultStatus != AuctionResultStatus.PENDING_SELLER_CONFIRMATION)
                return;

            var now = DateTime.UtcNow;
            result.WinnerId = null;
            result.WinType = AuctionWinType.NONE;
            result.IsSellerApproved = false;
            result.AuctionResultStatus = AuctionResultStatus.FAILED;
            result.CancelledAt = now;
            result.CancelledReason = "Người bán không phản hồi quyết định trong thời hạn quy định. Phiên đấu giá kết thúc thất bại.";
            cancelledReason = result.CancelledReason;

            if (result.Auction?.SimNumber != null)
            {
                result.Auction.SimNumber.SimStatus = SimStatus.AVAILABLE;
            }

            if (result.RunnerUpParticipant != null)
            {
                result.RunnerUpParticipant.Status = ParticipantStatus.LOST;
                var runnerUpDeposit = result.RunnerUpParticipant.Deposits.FirstOrDefault(d => d.DepositStatus == DepositStatus.LOCKED);
                var runnerUpWallet = result.RunnerUpParticipant.UserAccount?.Wallet;

                if (runnerUpDeposit != null && runnerUpWallet != null)
                {
                    runnerUpDeposit.DepositStatus = DepositStatus.RELEASED;
                    runnerUpDeposit.ReleasedAT = now;

                    var relJournal = await _ledgerService.PostAuctionDepositReleaseAsync(
                        runnerUpWallet.Id,
                        runnerUpDeposit.DepositAmount,
                        runnerUpDeposit.Id,
                        cancellationToken);

                    var refundTx = new AuctionTransaction
                    {
                        Id = Guid.NewGuid(),
                        WalletId = runnerUpWallet.Id,
                        AuctionId = result.AuctionId,
                        AuctionDeposit = runnerUpDeposit,
                        AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                        TransactionStatus = TransactionStatus.COMPLETED,
                        Amount = runnerUpDeposit.DepositAmount,
                        BalanceBefore = runnerUpWallet.AvailableBalance,
                        BalanceAfter = runnerUpWallet.AvailableBalance,
                        LedgerJournalId = relJournal.Id,
                        JournalCode = relJournal.JournalCode,
                        CreatedAt = now,
                        CompletedAt = now
                    };
                    await _context.AuctionTransactions.AddAsync(refundTx, cancellationToken);

                    runnerUpRefundUserId = result.RunnerUpParticipant.UserAccountId;
                    runnerUpRefundAmount = runnerUpDeposit.DepositAmount;
                }
            }

            if (result.Auction?.AuctionRule?.SellerDepositAmount > 0)
            {
                var sellerWallet = await _context.Wallets.FirstOrDefaultAsync(w => w.UserAccountId == result.Auction.AuthorId, cancellationToken);
                await _depositHelper.TryReleaseSellerListingDepositAsync(
                    _context,
                    _ledgerService,
                    sellerWallet,
                    result.AuctionId,
                    result.Auction.AuctionRule.SellerDepositAmount,
                    now,
                    cancellationToken);
            }

            if (result.Auction != null)
            {
                sellerId = result.Auction.AuthorId;
                auctionCode = result.Auction.AuctionCode;
                phoneNumber = result.Auction.SimNumber?.PhoneNumber;
            }

            await _context.SaveChangesAsync(cancellationToken);
            if (scope != null) await scope.CommitAsync(cancellationToken);
            hasCommitted = true;
        }

        if (!hasCommitted) return;

        if (_notificationService != null)
        {
            if (runnerUpRefundUserId.HasValue)
            {
                await _notificationService.SendNotificationAsync(
                    userId: runnerUpRefundUserId.Value,
                    type: NotificationType.AUCTION_DEPOSIT_REFUNDED,
                    title: $"ℹ️ Phiên đấu giá SIM {phoneNumber} đã kết thúc",
                    content: $"Người bán đã quá hạn phản hồi trao quyền mua SIM. Tiền cọc {runnerUpRefundAmount:N0} VNĐ của bạn đã được giải phóng hoàn trả về ví khả dụng.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }

            if (sellerId.HasValue)
            {
                await _notificationService.SendNotificationAsync(
                    userId: sellerId.Value,
                    type: NotificationType.AUCTION_FAILED,
                    title: $"⚠️ Quá hạn duyệt bán cho Á quân phiên {auctionCode}",
                    content: $"Bạn đã quá hạn phản hồi quyết định duyệt bán SIM {phoneNumber} cho Á quân. Phiên đấu giá đã kết thúc và SIM đã trở lại trạng thái khả dụng.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }
        }

        await _realtimeNotifier.NotifyAuctionFailedAsync(auctionId, cancelledReason ?? string.Empty, cancellationToken);
    }
}
