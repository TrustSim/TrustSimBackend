using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.DTOs.Responses;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;

/// <summary>
/// Xử lý kết thúc phiên đấu giá kiểu Anh (AUCTION_END), quyết toán cọc/Escrow, bắn SignalR và tạo thông báo hậu kỳ.
/// </summary>
public sealed class AuctionEndJobHandler : IAuctionDelayJobHandler
{
    private readonly TrustSimDbContext _context;
    private readonly IAuctionRealtimeNotifier _realtimeNotifier;
    private readonly ILedgerService _ledgerService;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly SellerListingDepositHelper _depositHelper;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AuctionEndJobHandler> _logger;
    private readonly AuctionDefaultSettings _auctionDefaults;
    private readonly IRedisAuctionCacheService? _redisCache;
    private readonly INotificationService? _notificationService;
    private readonly IAuctionSettlementScopeFactory? _settlementScopes;

    public AuctionEndJobHandler(
        TrustSimDbContext context,
        IAuctionRealtimeNotifier realtimeNotifier,
        ILedgerService ledgerService,
        IAuctionDelayQueueService delayQueue,
        SellerListingDepositHelper depositHelper,
        IServiceScopeFactory scopeFactory,
        ILogger<AuctionEndJobHandler> logger,
        IOptions<AuctionDefaultSettings> auctionDefaultOptions,
        IRedisAuctionCacheService? redisCache = null,
        INotificationService? notificationService = null,
        IAuctionSettlementScopeFactory? settlementScopes = null)
    {
        _context = context;
        _realtimeNotifier = realtimeNotifier;
        _ledgerService = ledgerService;
        _delayQueue = delayQueue;
        _depositHelper = depositHelper;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _auctionDefaults = auctionDefaultOptions.Value;
        _redisCache = redisCache;
        _notificationService = notificationService;
        _settlementScopes = settlementScopes;
    }

    public bool CanHandle(string jobType) => jobType == AuctionDelayJobTypes.AUCTION_END;

    public async Task HandleAsync(AuctionDelayJob job, CancellationToken cancellationToken)
    {
        await WaitForPendingRedisBidFlushAsync(job.AuctionId, cancellationToken);

        var now = DateTime.UtcNow;
        var hasBidsOutcome = false;
        var hasCommitted = false;
        string auctionCode = string.Empty;
        string? phoneNumber = null;
        Guid authorId = Guid.Empty;
        decimal startingPrice = 0m;
        var noBidsRefunds = new List<(Guid UserId, decimal Amount)>();
        var loserRefunds = new List<(Guid UserId, decimal Amount)>();
        AuctionResultDto? resultDto = null;
        Guid? settledTradeId = null;
        string? settledTradeCode = null;
        DateTime? signingDeadline = null;
        int signingGraceHours = 24;
        Guid? winnerUserId = null;
        string winnerName = "Người tham gia";
        decimal topBidAmount = 0m;
        DateTime paymentDeadline = now;

        await using (var scope = await _settlementScopes.BeginOptionalAsync(job.AuctionId, cancellationToken))
        {
            var auction = await _context.Auctions
                .Include(a => a.AuctionRule)
                .Include(a => a.SimNumber)
                .Include(a => a.Bids)
                .Include(a => a.Participants)
                    .ThenInclude(p => p.Deposits)
                .Include(a => a.Participants)
                    .ThenInclude(p => p.UserAccount)
                        .ThenInclude(u => u!.Wallet)
                .FirstOrDefaultAsync(a => a.Id == job.AuctionId, cancellationToken);

            if (auction == null || auction.AuctionStatus != AuctionStatus.ACTIVE)
            {
                return;
            }

            auction.AuctionStatus = AuctionStatus.END;
            auction.IsActive = false;
            auction.LockVersion++;

            auctionCode = auction.AuctionCode;
            phoneNumber = auction.SimNumber?.PhoneNumber;
            authorId = auction.AuthorId;
            startingPrice = auction.StartingPrice;

            var acceptedBids = auction.Bids
                .Where(b => b.Status == BidStatus.ACCEPTED || b.Status == BidStatus.WINNING || b.Status == BidStatus.OUTBIB)
                .OrderByDescending(b => b.BidAmount)
                .ToList();

            var topBid = acceptedBids.FirstOrDefault();
            if (topBid == null)
            {
                noBidsRefunds = await PrepareNoBidsEndAsync(auction, now, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                if (scope != null) await scope.CommitAsync(cancellationToken);
                hasCommitted = true;
            }
            else
            {
                hasBidsOutcome = true;
                var runnerUpBid = acceptedBids.Skip(1).FirstOrDefault();
                var runnerUpParticipant = runnerUpBid != null
                    ? auction.Participants.FirstOrDefault(p => p.Id == runnerUpBid.ParticipantId)
                    : null;
                var winnerParticipant = auction.Participants.FirstOrDefault(p => p.Id == topBid.ParticipantId);
                topBid.Status = BidStatus.WINNING;

                var graceMinutes = SellerListingDepositHelper.ResolvePaymentGraceMinutes(auction.AuctionRule, _auctionDefaults.DefaultPaymentGracePeriodHours);
                paymentDeadline = now.AddMinutes(graceMinutes);

                var resultEntity = new AuctionResult
                {
                    Id = Guid.NewGuid(),
                    AuctionId = auction.Id,
                    InitialWinnerId = winnerParticipant?.Id,
                    InitialWinningPrice = topBid.BidAmount,
                    WinnerId = winnerParticipant?.Id,
                    FinalPrice = topBid.BidAmount,
                    RunnerUpParticipantId = runnerUpParticipant?.Id,
                    RunnerUpFinalPrice = runnerUpBid?.BidAmount,
                    WinType = AuctionWinType.NONE,
                    AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT,
                    PaymentDeadline = paymentDeadline,
                    DeterminedAt = now,
                    ConfirmedAt = now
                };
                await _context.AuctionResults.AddAsync(resultEntity, cancellationToken);

                loserRefunds = await RefundLoserDepositsAsync(auction, winnerParticipant, runnerUpParticipant, now, cancellationToken);

                TradeTransaction? settledTrade = null;
                if (winnerParticipant?.UserAccount?.Wallet != null)
                {
                    var winWallet = winnerParticipant.UserAccount.Wallet;
                    var winnerDeposit = winnerParticipant.Deposits.FirstOrDefault(d => d.DepositStatus == DepositStatus.LOCKED);
                    var depositPaid = winnerDeposit?.DepositAmount ?? 0m;
                    var remainingRequired = topBid.BidAmount - depositPaid;

                    if (winWallet.AvailableBalance >= remainingRequired)
                    {
                        settledTrade = await SettleWinnerImmediatelyAsync(
                            auction,
                            winnerParticipant,
                            winWallet,
                            winnerDeposit,
                            topBid.BidAmount,
                            depositPaid,
                            remainingRequired,
                            resultEntity,
                            now,
                            cancellationToken);
                    }
                    else
                    {
                        await CollectProgressiveMarginAsync(
                            auction,
                            winnerParticipant,
                            winWallet,
                            topBid.BidAmount,
                            depositPaid,
                            resultEntity,
                            paymentDeadline,
                            now,
                            cancellationToken);
                    }
                }

                await _context.SaveChangesAsync(cancellationToken);
                if (scope != null) await scope.CommitAsync(cancellationToken);
                hasCommitted = true;

                settledTradeId = settledTrade?.Id;
                settledTradeCode = settledTrade?.TradeTransactionCode;
                signingDeadline = settledTrade?.SigningDeadline;
                signingGraceHours = auction.AuctionRule?.SigningGracePeriodHours ?? _auctionDefaults.DefaultSigningGracePeriodHours;
                winnerUserId = winnerParticipant?.UserAccountId;
                winnerName = winnerParticipant?.UserAccount?.UserName ?? "Người tham gia";
                topBidAmount = topBid.BidAmount;

                resultDto = new AuctionResultDto
                {
                    Id = resultEntity.Id,
                    AuctionId = resultEntity.AuctionId,
                    WinnerId = resultEntity.WinnerId,
                    WinnerUserName = winnerParticipant?.UserAccount?.UserName,
                    FinalPrice = resultEntity.FinalPrice,
                    InitialWinnerId = resultEntity.InitialWinnerId,
                    InitialWinningPrice = resultEntity.InitialWinningPrice,
                    RunnerUpParticipantId = resultEntity.RunnerUpParticipantId,
                    RunnerUpFinalPrice = resultEntity.RunnerUpFinalPrice,
                    WinType = resultEntity.WinType,
                    AuctionResultStatus = resultEntity.AuctionResultStatus,
                    PaymentDeadline = resultEntity.PaymentDeadline,
                    SettledAt = resultEntity.SettledAt,
                    DeterminedAt = resultEntity.DeterminedAt,
                    ConfirmedAt = resultEntity.ConfirmedAt
                };
            }
        }

        if (!hasCommitted) return;

        if (_redisCache != null)
        {
            await _redisCache.EvictAuctionCacheWithTtlAsync(job.AuctionId, TimeSpan.FromHours(24), cancellationToken);
        }

        if (!hasBidsOutcome)
        {
            await SendNoBidsPostCommitAsync(job.AuctionId, auctionCode, phoneNumber, authorId, startingPrice, noBidsRefunds, cancellationToken);
            return;
        }

        if (settledTradeId.HasValue && signingDeadline.HasValue)
        {
            await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
            {
                AuctionId = job.AuctionId,
                JobType = AuctionDelayJobTypes.SIGNING_DEADLINE,
                ExecuteAt = signingDeadline.Value,
                ExtraData = settledTradeId.Value.ToString()
            }, cancellationToken);
        }
        else if (winnerUserId.HasValue)
        {
            await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
            {
                AuctionId = job.AuctionId,
                JobType = AuctionDelayJobTypes.PAYMENT_DEADLINE,
                ExecuteAt = paymentDeadline
            }, cancellationToken);
        }

        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            job.AuctionId,
            AuctionStatus.END.ToString(),
            resultDto!.WinnerId,
            resultDto.FinalPrice,
            cancellationToken);

        await _realtimeNotifier.NotifyAuctionEndedAsync(job.AuctionId, resultDto, cancellationToken);
        _logger.LogInformation("[LiveAuctionWorker] 🏁 Phiên '{Code}' đã kết thúc. Người thắng: {WinnerId}, Giá: {Price:N0} VNĐ",
            auctionCode, resultDto.WinnerId, resultDto.FinalPrice);

        if (_notificationService != null)
        {
            foreach (var (loserUserId, amount) in loserRefunds)
            {
                await _notificationService.SendNotificationAsync(
                    userId: loserUserId,
                    type: NotificationType.AUCTION_DEPOSIT_REFUNDED,
                    title: $"💵 Hoàn cọc phiên {auctionCode}",
                    content: $"Phiên đấu giá SIM {phoneNumber} đã kết thúc. Khoản tiền cọc {amount:N0} VNĐ của bạn đã được hoàn trả về ví khả dụng.",
                    referenceType: "Auction",
                    referenceId: job.AuctionId,
                    cancellationToken: cancellationToken);
            }
        }

        await SendPostEndNotificationsAsync(
            job.AuctionId,
            auctionCode,
            phoneNumber,
            authorId,
            winnerUserId,
            winnerName,
            topBidAmount,
            settledTradeId,
            settledTradeCode,
            signingGraceHours,
            paymentDeadline,
            cancellationToken);
    }

    /// <summary>
    /// Chờ ngắn tối đa ~800ms nếu lượt bid dẫn đầu trên Redis chưa kịp được PersistenceWorker xả xuống DB,
    /// đảm bảo không bỏ sót lượt bid ở 500ms cuối trước khi khóa sổ.
    /// </summary>
    private async Task WaitForPendingRedisBidFlushAsync(Guid auctionId, CancellationToken cancellationToken)
    {
        if (_redisCache == null) return;

        var topRedisBids = await _redisCache.GetTopBiddersAsync(auctionId, 1, cancellationToken);
        if (topRedisBids == null || topRedisBids.Count == 0)
        {
            return;
        }

        var topBidId = topRedisBids[0].BidId;
        const int maxAttempts = 8;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var existsInDb = await _context.Bids
                .AsNoTracking()
                .AnyAsync(b => b.Id == topBidId, cancellationToken);

            if (existsInDb)
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }

        _logger.LogWarning(
            "[LiveAuctionWorker] Hết thời gian chờ PersistenceWorker xả bid cuối {BidId} cho phiên {AuctionId}, tiếp tục chốt theo dữ liệu DB hiện có.",
            topBidId, auctionId);
    }

    private async Task<List<(Guid UserId, decimal Amount)>> PrepareNoBidsEndAsync(
        AuctionEntity auction,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var refunds = new List<(Guid UserId, decimal Amount)>();

        if (auction.SimNumber != null)
        {
            auction.SimNumber.SimStatus = SimStatus.AVAILABLE;
        }

        var noWinnerResult = new AuctionResult
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            WinnerId = null,
            FinalPrice = auction.StartingPrice,
            AuctionResultStatus = AuctionResultStatus.FAILED,
            CancelledAt = now,
            CancelledReason = "Phiên đấu giá kết thúc không có người tham gia đặt giá. Toàn bộ tiền cọc đã được hoàn trả.",
            DeterminedAt = now,
            ConfirmedAt = now
        };
        await _context.AuctionResults.AddAsync(noWinnerResult, cancellationToken);

        foreach (var p in auction.Participants)
        {
            p.Status = ParticipantStatus.REFUNDED;
            var w = p.UserAccount?.Wallet;
            var dep = p.Deposits.FirstOrDefault(d => d.DepositStatus == DepositStatus.LOCKED);

            if (w != null && dep != null)
            {
                dep.DepositStatus = DepositStatus.RELEASED;
                dep.ReleasedAT = now;

                var relJournal = await _ledgerService.PostAuctionDepositReleaseAsync(w.Id, dep.DepositAmount, dep.Id, cancellationToken);
                var refundTx = new AuctionTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = w.Id,
                    AuctionId = auction.Id,
                    AuctionDeposit = dep,
                    AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                    TransactionStatus = TransactionStatus.COMPLETED,
                    Amount = dep.DepositAmount,
                    BalanceBefore = w.AvailableBalance,
                    BalanceAfter = w.AvailableBalance,
                    LedgerJournalId = relJournal.Id,
                    JournalCode = relJournal.JournalCode,
                    CreatedAt = now,
                    CompletedAt = now
                };
                await _context.AuctionTransactions.AddAsync(refundTx, cancellationToken);
                refunds.Add((p.UserAccountId, dep.DepositAmount));
            }

            if (w != null && !await SellerListingDepositHelper.HasActiveBuyerFreezeObligationAsync(_context, p.UserAccountId, auction.Id, cancellationToken))
            {
                w.RestoreFromAuctionFreeze();
            }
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

        return refunds;
    }

    private async Task SendNoBidsPostCommitAsync(
        Guid auctionId,
        string auctionCode,
        string? phoneNumber,
        Guid authorId,
        decimal startingPrice,
        List<(Guid UserId, decimal Amount)> refundedUsers,
        CancellationToken cancellationToken)
    {
        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            auctionId,
            AuctionStatus.END.ToString(),
            null,
            startingPrice,
            cancellationToken);

        await _realtimeNotifier.NotifyAuctionFailedAsync(auctionId, "Phiên đấu giá kết thúc không có người tham gia đặt giá.", cancellationToken);

        if (_notificationService != null)
        {
            foreach (var (userId, amount) in refundedUsers)
            {
                await _notificationService.SendNotificationAsync(
                    userId: userId,
                    type: NotificationType.AUCTION_DEPOSIT_REFUNDED,
                    title: $"ℹ️ Hoàn tiền cọc phiên {auctionCode}",
                    content: $"Phiên đấu giá SIM {phoneNumber} kết thúc mà không có lượt đặt giá nào. Tiền cọc {amount:N0} VNĐ của bạn đã được hoàn trả về ví khả dụng.",
                    referenceType: "Auction",
                    referenceId: auctionId,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }

            await _notificationService.SendNotificationAsync(
                userId: authorId,
                type: NotificationType.AUCTION_FAILED,
                title: $"ℹ️ Phiên đấu giá SIM {phoneNumber} kết thúc thất bại",
                content: $"Phiên đấu giá {auctionCode} đã kết thúc nhưng không có lượt đặt giá nào. SIM đã được chuyển về trạng thái Sẵn sàng.",
                referenceType: "Auction",
                referenceId: auctionId,
                sendEmail: true,
                cancellationToken: cancellationToken);
        }
    }

    private async Task<List<(Guid UserId, decimal Amount)>> RefundLoserDepositsAsync(
        AuctionEntity auction,
        AuctionParticipant? winnerParticipant,
        AuctionParticipant? runnerUpParticipant,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var refunds = new List<(Guid UserId, decimal Amount)>();

        foreach (var p in auction.Participants)
        {
            if (winnerParticipant != null && p.Id == winnerParticipant.Id)
            {
                p.Status = ParticipantStatus.WON;
                // Giữ nguyên trạng thái FROZEN của Winner cho đến khi SettleWinnerImmediatelyAsync chuyển sang PendingSignature (hoặc tiếp tục giữ FROZEN ở PENDING_PAYMENT)
                continue;
            }

            p.Status = (runnerUpParticipant != null && p.Id == runnerUpParticipant.Id)
                ? ParticipantStatus.RUNNER_UP
                : ParticipantStatus.LOST;

            var wallet = p.UserAccount?.Wallet;
            var dep = p.Deposits.FirstOrDefault(d => d.DepositStatus == DepositStatus.LOCKED);

            if (wallet != null && dep != null)
            {
                dep.DepositStatus = DepositStatus.RELEASED;
                dep.ReleasedAT = now;

                var relJournal = await _ledgerService.PostAuctionDepositReleaseAsync(wallet.Id, dep.DepositAmount, dep.Id, cancellationToken);
                var refundTx = new AuctionTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = wallet.Id,
                    AuctionId = auction.Id,
                    AuctionDeposit = dep,
                    AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                    TransactionStatus = TransactionStatus.COMPLETED,
                    Amount = dep.DepositAmount,
                    BalanceBefore = wallet.AvailableBalance - dep.DepositAmount,
                    BalanceAfter = wallet.AvailableBalance,
                    LedgerJournalId = relJournal.Id,
                    JournalCode = relJournal.JournalCode,
                    CreatedAt = now,
                    CompletedAt = now
                };
                await _context.AuctionTransactions.AddAsync(refundTx, cancellationToken);
                refunds.Add((p.UserAccountId, dep.DepositAmount));
            }

            if (wallet != null && !await SellerListingDepositHelper.HasActiveBuyerFreezeObligationAsync(_context, p.UserAccountId, auction.Id, cancellationToken))
            {
                wallet.RestoreFromAuctionFreeze();
            }
        }

        return refunds;
    }

    private async Task<TradeTransaction> SettleWinnerImmediatelyAsync(
        AuctionEntity auction,
        AuctionParticipant winnerParticipant,
        Wallet winWallet,
        AuctionDeposit? winnerDeposit,
        decimal bidAmount,
        decimal depositPaid,
        decimal remainingRequired,
        AuctionResult resultEntity,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var escrowId = Guid.NewGuid();
        var tradeId = Guid.NewGuid();
        var signingGraceMinutes = auction.AuctionRule?.SigningGracePeriodMinutes ?? (_auctionDefaults.DefaultSigningGracePeriodHours * 60);
        var signingDeadline = now.AddMinutes(signingGraceMinutes);

        var trade = new TradeTransaction
        {
            Id = tradeId,
            TradeTransactionCode = $"TRD-{now:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}",
            TradeTransactionStatus = TradeTransactionStatus.PendingSignature,
            AuctionId = auction.Id,
            BuyerId = winnerParticipant.UserAccountId,
            SellerId = auction.AuthorId,
            SimNumberId = auction.SimNumberId,
            EscrowDeadline = null,
            SigningDeadline = signingDeadline,
            TransferDeadline = null,
            LiquidationDeadline = null,
            CompletedAt = null,
            CancelledAt = null,
            IsActive = true
        };

        var contract = new TransferContract
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = trade.Id,
            ContractStatus = ContractStatus.DRAFT,
            DocumentUrl = string.Empty,
            DocumentHash = string.Empty
        };
        trade.TransferContract = contract;

        var escrow = new Escrow
        {
            Id = escrowId,
            TradeTransactionId = trade.Id,
            EscrowAmount = bidAmount,
            EscrowStatus = EscrowStatus.HELD,
            AuctionDepositId = winnerDeposit?.Id,
            HeldAt = now
        };
        trade.Escrow = escrow;

        var journal = await _ledgerService.PostEscrowHoldAsync(winWallet.Id, bidAmount, depositPaid, escrowId, cancellationToken);

        if (winnerDeposit != null)
        {
            winnerDeposit.DepositStatus = DepositStatus.APPLIED_TO_ESCROW;
            winnerDeposit.AppliedtoEscrowedAt = now;
            winnerDeposit.Escrow = escrow;
        }

        var auctionTx = new AuctionTransaction
        {
            Id = Guid.NewGuid(),
            WalletId = winWallet.Id,
            AuctionId = auction.Id,
            EscrowId = escrowId,
            AuctionTransactionType = AuctionTransactionType.ESCROW_HOLD,
            TransactionStatus = TransactionStatus.COMPLETED,
            Amount = bidAmount,
            BalanceBefore = winWallet.AvailableBalance + remainingRequired,
            BalanceAfter = winWallet.AvailableBalance,
            LedgerJournalId = journal.Id,
            JournalCode = journal.JournalCode,
            CreatedAt = now,
            CompletedAt = now
        };
        await _context.AuctionTransactions.AddAsync(auctionTx, cancellationToken);

        if (auction.SimNumber != null)
        {
            auction.SimNumber.SimStatus = SimStatus.TRANSFERRING;
        }

        if (!await SellerListingDepositHelper.HasActiveBuyerFreezeObligationAsync(_context, winnerParticipant.UserAccountId, auction.Id, cancellationToken))
        {
            winWallet.RestoreFromAuctionFreeze();
        }
        resultEntity.AuctionResultStatus = AuctionResultStatus.CONFIRMED;
        resultEntity.WinType = AuctionWinType.ORIGINAL_WINNER;
        resultEntity.SettledAt = now;

        await _context.Escrows.AddAsync(escrow, cancellationToken);
        await _context.TradeTransactions.AddAsync(trade, cancellationToken);
        return trade;
    }

    private async Task CollectProgressiveMarginAsync(
        AuctionEntity auction,
        AuctionParticipant winnerParticipant,
        Wallet winWallet,
        decimal bidAmount,
        decimal depositPaid,
        AuctionResult resultEntity,
        DateTime paymentDeadline,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var marginRate = auction.AuctionRule?.MarginPercentage ?? _auctionDefaults.DefaultMarginPercentage;
        var requiredMarginTotal = Math.Round(bidAmount * marginRate, 2);
        var deltaMargin = Math.Max(0, requiredMarginTotal - depositPaid);

        if (deltaMargin > 0 && winWallet.AvailableBalance > 0)
        {
            var actualHoldAmount = Math.Min(winWallet.AvailableBalance, deltaMargin);
            var addDepositId = Guid.NewGuid();
            var depCode = $"DEP-ADD-{now:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}";

            var holdJournal = await _ledgerService.PostAuctionProgressiveDepositLockAsync(
                winWallet.Id,
                actualHoldAmount,
                addDepositId,
                auction.Id,
                cancellationToken);

            var progressiveDeposit = new AuctionDeposit
            {
                Id = addDepositId,
                ParticipantId = winnerParticipant.Id,
                DepositCode = depCode,
                DepositAmount = actualHoldAmount,
                DepositType = DepositType.PROGRESSIVE_ADDITIONAL,
                DepositStatus = DepositStatus.LOCKED,
                AuctionTransactionId = Guid.NewGuid()
            };

            var lockTx = new AuctionTransaction
            {
                Id = progressiveDeposit.AuctionTransactionId,
                WalletId = winWallet.Id,
                AuctionId = auction.Id,
                AuctionDeposit = progressiveDeposit,
                AuctionTransactionType = AuctionTransactionType.AUCTION_PROGRESSIVE_DEPOSIT_LOCK,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = actualHoldAmount,
                BalanceBefore = winWallet.AvailableBalance + actualHoldAmount,
                BalanceAfter = winWallet.AvailableBalance,
                LedgerJournalId = holdJournal.Id,
                JournalCode = holdJournal.JournalCode,
                CreatedAt = now,
                CompletedAt = now
            };

            await _context.AuctionDeposits.AddAsync(progressiveDeposit, cancellationToken);
            await _context.AuctionTransactions.AddAsync(lockTx, cancellationToken);

            _logger.LogInformation(
                "[LiveAuctionWorker] 🔒 Đã thu cọc bổ sung lũy tiến {Amount:N0} VNĐ từ Winner {User} cho phiên {Auction}",
                actualHoldAmount, winnerParticipant.UserAccount?.UserName, auction.AuctionCode);
        }

        // Giữ nguyên trạng thái FROZEN suốt giai đoạn PENDING_PAYMENT cho đến khi thanh toán đủ sang PendingSignature hoặc quá hạn DEFAULTED
        if (winWallet.WalletStatus == WalletStatus.ACTIVE)
        {
            winWallet.WalletStatus = WalletStatus.FROZEN;
            winWallet.FrozenAt = now;
            winWallet.FrozenReason = $"Đang chờ thanh toán phiên đấu giá {auction.AuctionCode}.";
        }
        resultEntity.AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT;
        resultEntity.WinType = AuctionWinType.NONE;
        resultEntity.PaymentDeadline = paymentDeadline;
    }

    private async Task SendPostEndNotificationsAsync(
        Guid auctionId,
        string auctionCode,
        string? phoneNumber,
        Guid authorId,
        Guid? winnerUserId,
        string winnerName,
        decimal topBidAmount,
        Guid? settledTradeId,
        string? settledTradeCode,
        int signingGraceHours,
        DateTime paymentDeadline,
        CancellationToken cancellationToken)
    {
        if (settledTradeId.HasValue && winnerUserId.HasValue)
        {
            string? winningNoticeUrl = null;
            try
            {
                using var pdfScope = _scopeFactory.CreateScope();
                var pdfService = pdfScope.ServiceProvider.GetService<IPdfContractService>();
                if (pdfService != null)
                {
                    winningNoticeUrl = await pdfService.EnsureWinningNoticeUploadedAsync(settledTradeId.Value, cancellationToken);
                    _logger.LogInformation("[LiveAuctionWorker] 📄 Đã tạo và lưu Phiếu chốt giá trúng trên Supabase CDN: {Url}", winningNoticeUrl);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[LiveAuctionWorker] Lỗi khi tạo Phiếu chốt giá trúng cho Trade {TradeCode}", settledTradeCode);
            }

            if (_notificationService != null)
            {
                await _notificationService.SendNotificationAsync(
                    userId: winnerUserId.Value,
                    type: NotificationType.CONTRACT_SIGNING_REQUIRED,
                    title: $"📝 Yêu cầu ký hợp đồng SIM {phoneNumber}!",
                    content: $"Chúc mừng bạn đã trúng đấu giá SIM {phoneNumber} với mức giá {topBidAmount:N0} VNĐ (Đã thanh toán Escrow). Vui lòng xem biên bản chốt giá trúng và ký hợp đồng điện tử trong vòng {signingGraceHours} giờ.",
                    actionUrl: winningNoticeUrl ?? $"/trades/{settledTradeId.Value}",
                    referenceType: "TradeTransaction",
                    referenceId: settledTradeId.Value,
                    sendEmail: true,
                    cancellationToken: cancellationToken);

                await _notificationService.SendNotificationAsync(
                    userId: authorId,
                    type: NotificationType.CONTRACT_SIGNING_REQUIRED,
                    title: $"📝 Người thắng {winnerName} đã thanh toán! Vui lòng ký hợp đồng",
                    content: $"Phiên {auctionCode} đã kết thúc. Người thắng ({winnerName}) đã thanh toán đủ {topBidAmount:N0} VNĐ vào Escrow. Vui lòng xem biên bản chốt giá trúng và ký hợp đồng điện tử trong vòng {signingGraceHours} giờ.",
                    actionUrl: winningNoticeUrl ?? $"/trades/{settledTradeId.Value}",
                    referenceType: "TradeTransaction",
                    referenceId: settledTradeId.Value,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }
        }
        else if (winnerUserId.HasValue && _notificationService != null)
        {
            await _notificationService.SendNotificationAsync(
                userId: winnerUserId.Value,
                type: NotificationType.AUCTION_WON,
                title: $"🏆 Bạn đã thắng đấu giá SIM {phoneNumber}!",
                content: $"Mức giá trúng của bạn là {topBidAmount:N0} VNĐ. Vui lòng nạp thêm và hoàn tất thanh toán trước {paymentDeadline.ToVietnamTimeString("HH:mm dd/MM/yyyy")}.",
                actionUrl: $"/auctions/{auctionId}/payment",
                referenceType: "Auction",
                referenceId: auctionId,
                sendEmail: true,
                cancellationToken: cancellationToken);

            await _notificationService.SendNotificationAsync(
                userId: authorId,
                type: NotificationType.SYSTEM_ALERT,
                title: $"ℹ️ Phiên SIM {phoneNumber} đã kết thúc (Chờ thanh toán)",
                content: $"Phiên đấu giá {auctionCode} đã kết thúc. Người thắng là {winnerName} với mức giá {topBidAmount:N0} VNĐ (Chưa thanh toán - Hạn thanh toán đến {paymentDeadline.ToVietnamTimeString("HH:mm dd/MM/yyyy")}). Hệ thống sẽ tự động thông báo khi người thắng thanh toán hoặc quá hạn.",
                referenceType: "Auction",
                referenceId: auctionId,
                sendEmail: true,
                cancellationToken: cancellationToken);
        }
    }
}
