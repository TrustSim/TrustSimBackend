using MediatR;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.DTOs.Responses;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Auction.Commands;

public class ForfeitWinnerPurchaseCommandHandler : IRequestHandler<ForfeitWinnerPurchaseCommand, AuctionResultDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILedgerService _ledgerService;
    private readonly INotificationService _notificationService;
    private readonly IAuctionRealtimeNotifier _realtimeNotifier;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly AuctionDefaultSettings _auctionDefaults;
    private readonly ISellerListingDepositService? _sellerDepositService;
    private readonly IRedisAuctionCacheService? _redisCache;

    public ForfeitWinnerPurchaseCommandHandler(
        IUnitOfWork unitOfWork,
        ILedgerService ledgerService,
        INotificationService notificationService,
        IAuctionRealtimeNotifier realtimeNotifier,
        IAuctionDelayQueueService delayQueue,
        IOptions<AuctionDefaultSettings> auctionDefaultOptions,
        ISellerListingDepositService? sellerDepositService = null,
        IRedisAuctionCacheService? redisCache = null)
    {
        _unitOfWork = unitOfWork;
        _ledgerService = ledgerService;
        _notificationService = notificationService;
        _realtimeNotifier = realtimeNotifier;
        _delayQueue = delayQueue;
        _auctionDefaults = auctionDefaultOptions.Value;
        _sellerDepositService = sellerDepositService;
        _redisCache = redisCache;
    }

    public async Task<AuctionResultDto> Handle(ForfeitWinnerPurchaseCommand request, CancellationToken cancellationToken)
    {
        var auction = await _unitOfWork.Auctions.GetByIdAsync(request.AuctionId, cancellationToken);
        if (auction == null)
            throw new NotFoundException($"Không tìm thấy phiên đấu giá với ID '{request.AuctionId}'.");

        var participant = await _unitOfWork.Auctions.GetParticipantAsync(request.AuctionId, request.UserId, cancellationToken);
        if (participant == null || participant.Status != ParticipantStatus.WON)
            throw new ForbiddenAccessException("Bạn không phải là Người thắng cuộc trong phiên đấu giá này.");

        var auctionResult = await _unitOfWork.Auctions.GetResultByAuctionIdAsync(auction.Id, cancellationToken);
        if (auctionResult == null || auctionResult.AuctionResultStatus != AuctionResultStatus.PENDING_PAYMENT)
            throw new BadRequestException("Phiên đấu giá không ở trạng thái chờ người thắng thanh toán (PENDING_PAYMENT).");

        var winnerWallet = await _unitOfWork.Wallets.GetByUserIdAsync(request.UserId, cancellationToken);
        if (winnerWallet == null)
            throw new NotFoundException("Không tìm thấy ví tiền của người dùng.");

        var sellerWallet = await _unitOfWork.Wallets.GetByUserIdAsync(auction.AuthorId, cancellationToken);
        if (sellerWallet == null)
            throw new NotFoundException("Không tìm thấy ví tiền của Người bán để bồi thường.");

        var now = DateTime.UtcNow;

        // 1. Hủy job hẹn giờ Payment Deadline trong Delay Queue
        await _delayQueue.CancelJobAsync(auction.Id, AuctionDelayJobTypes.PAYMENT_DEADLINE, cancellationToken);

        // 2. Tịch thu cọc và bồi thường 50% Seller / 50% Sàn qua Sổ cái kép
        participant.Status = ParticipantStatus.DEFAULTED;
        _unitOfWork.Auctions.UpdateParticipant(participant);

        var lockedDeposits = participant.Deposits.Where(d => d.DepositStatus == DepositStatus.LOCKED).ToList();
        decimal totalDepositAmount = lockedDeposits.Sum(d => d.DepositAmount);
        decimal compensationAmount = 0m;

        if (lockedDeposits.Count > 0 && winnerWallet.LockedBalance >= totalDepositAmount)
        {
            compensationAmount = Math.Round(totalDepositAmount * _auctionDefaults.SellerCompensationRate, 2);
            auctionResult.SellerCompensationAmount = compensationAmount;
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
                dep.ForfeitedReason = string.IsNullOrWhiteSpace(request.Reason)
                    ? "Người thắng chủ động từ bỏ quyền mua SIM sau đấu giá."
                    : request.Reason;

                var forfeitureTx = new AuctionTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = winnerWallet.Id,
                    AuctionId = auction.Id,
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
                await _unitOfWork.AuctionTransactions.AddAsync(forfeitureTx, cancellationToken);
            }

            // Ghi nhận giao dịch nhận 50% tiền đền bù cho Người bán
            if (compensationAmount > 0)
            {
                var sellerCompTx = new AuctionTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = sellerWallet.Id,
                    AuctionId = auction.Id,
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
                await _unitOfWork.AuctionTransactions.AddAsync(sellerCompTx, cancellationToken);
            }
        }

        // Giải phóng đóng băng đấu giá cho Winner sau khi chuyển sang DEFAULTED (chỉ khi không có nghĩa vụ mua phiên khác và không đụng LOCKED/[ADMIN_FREEZE])
        if (!await _unitOfWork.Wallets.HasActiveAuctionOrTradeObligationAsync(request.UserId, auction.Id, cancellationToken))
        {
            winnerWallet.RestoreFromAuctionFreeze();
            _unitOfWork.Wallets.Update(winnerWallet);
        }

        // Bắn thông báo phạt cọc cho Winner trong mọi trường hợp bùng kèo
        await _notificationService.SendNotificationAsync(
            userId: request.UserId,
            type: NotificationType.AUCTION_DEPOSIT_FORFEITED,
            title: $"⚠️ Tịch thu tiền cọc phiên {auction.AuctionCode}",
            content: $"Bạn đã từ bỏ quyền mua SIM {auction.SimNumber?.PhoneNumber}. Tổng tiền cọc {totalDepositAmount:N0} VNĐ đã bị tịch thu theo quy chế.",
            referenceType: "Auction",
            referenceId: auction.Id,
            sendEmail: true,
            cancellationToken: cancellationToken);

        // 3. Cập nhật Bid của Winner cũ sang REJECTED
        var bids = await _unitOfWork.Bids.GetBidsByAuctionIdAsync(auction.Id, top: 200, cancellationToken);
        var winnerBid = bids.FirstOrDefault(b => b.ParticipantId == participant.Id && b.Status == BidStatus.WINNING);
        if (winnerBid != null)
        {
            winnerBid.Status = BidStatus.REJECTED;
            _unitOfWork.Bids.Update(winnerBid);
        }

        // 4. Bộ lọc liêm chính 3 tầng GapRate & Độc lập
        var rule = auction.AuctionRule;
        var minUniqueBidders = rule?.MinimumUniqueBiddersForRunnerUp ?? _auctionDefaults.MinimumUniqueBiddersForRunnerUp;
        var maxGapRatio = rule?.MaxPriceGapRatioForRunnerUp ?? _auctionDefaults.MaxPriceGapRatioForRunnerUp;
        var requireSellerApproval = rule?.RequireSellerApprovalForRunnerUp ?? true;

        var uniqueBiddersCount = bids.Select(b => b.ParticipantId).Distinct().Count();
        auctionResult.UniqueBiddersCount = uniqueBiddersCount;

        bool isShieldingDetected = false;
        string failureReason = string.Empty;
        AuctionParticipant? runnerUpParticipant = null;

        bool canOfferRunnerUp = auctionResult.WinType != AuctionWinType.RUNNER_UP_TAKEOVER
            && auctionResult.RunnerUpParticipantId.HasValue
            && auctionResult.RunnerUpParticipantId.Value != participant.Id
            && auctionResult.RunnerUpFinalPrice.HasValue
            && auctionResult.RunnerUpFinalPrice.Value > 0;

        if (canOfferRunnerUp)
        {
            var gapRatio = auctionResult.FinalPrice / auctionResult.RunnerUpFinalPrice!.Value;
            auctionResult.PriceGapRatio = Math.Round(gapRatio, 2);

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
                runnerUpParticipant = await _unitOfWork.Auctions.GetParticipantByIdAsync(auctionResult.RunnerUpParticipantId!.Value, cancellationToken);
                if (runnerUpParticipant == null)
                {
                    canOfferRunnerUp = false;
                    failureReason = "Không tìm thấy thông tin Người về nhì hợp lệ.";
                }
                else
                {
                    var runnerUpWallet = await _unitOfWork.Wallets.GetByUserIdAsync(runnerUpParticipant.UserAccountId, cancellationToken);
                    var runnerUpBusy = await _unitOfWork.Auctions.HasActiveBuyerCommitmentAsync(
                        runnerUpParticipant.UserAccountId,
                        excludeAuctionId: auction.Id,
                        cancellationToken);
                    if (runnerUpWallet == null || runnerUpWallet.WalletStatus != WalletStatus.ACTIVE || runnerUpBusy)
                    {
                        canOfferRunnerUp = false;
                        failureReason = "Á quân hiện đang tham gia phiên đấu giá khác hoặc ví không ở trạng thái ACTIVE nên không đủ điều kiện mời mua.";
                    }
                }
            }
        }
        else if (auctionResult.WinType == AuctionWinType.RUNNER_UP_TAKEOVER)
        {
            failureReason = "Á quân đã từ bỏ quyền mua SIM sau khi tiếp nhận phiên.";
        }
        else
        {
            failureReason = "Phiên đấu giá không có Người về nhì hợp lệ.";
        }

        // 5. Cây quyết định & Phát Thông báo
        if (isShieldingDetected || !canOfferRunnerUp)
        {
            auctionResult.WinnerId = null;
            auctionResult.WinType = AuctionWinType.NONE;
            auctionResult.AuctionResultStatus = isShieldingDetected ? AuctionResultStatus.INVALIDATED_SHIELDING : AuctionResultStatus.FAILED;
            auctionResult.CancelledAt = now;
            auctionResult.CancelledReason = !string.IsNullOrWhiteSpace(failureReason)
                ? failureReason
                : "Winner bùng kèo và không có Runner-Up.";
            _unitOfWork.Auctions.UpdateResult(auctionResult);

            var sim = await _unitOfWork.SimNumbers.GetByIdAsync(auction.SimNumberId, cancellationToken);
            if (sim != null)
            {
                sim.SimStatus = SimStatus.AVAILABLE;
                _unitOfWork.SimNumbers.Update(sim);
            }

            // Hoàn cọc cam kết bán cho Người bán một cách idempotent khi phiên kết thúc thất bại không có Á quân
            var sellerDeposit = auction.AuctionRule?.SellerDepositAmount ?? 0m;
            if (sellerDeposit > 0)
            {
                if (_sellerDepositService != null)
                {
                    await _sellerDepositService.TryReleaseSellerListingDepositAsync(
                        sellerWallet,
                        auction.Id,
                        sellerDeposit,
                        now,
                        cancellationToken);
                }
                else if (sellerWallet.LockedBalance >= sellerDeposit)
                {
                    var relJournal = await _ledgerService.PostSellerListingDepositReleaseAsync(
                        sellerWallet.Id,
                        sellerDeposit,
                        auction.Id,
                        cancellationToken);

                    var sellerRelTx = new AuctionTransaction
                    {
                        Id = Guid.NewGuid(),
                        WalletId = sellerWallet.Id,
                        AuctionId = auction.Id,
                        AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                        TransactionStatus = TransactionStatus.COMPLETED,
                        Amount = sellerDeposit,
                        BalanceBefore = sellerWallet.AvailableBalance - sellerDeposit,
                        BalanceAfter = sellerWallet.AvailableBalance,
                        LedgerJournalId = relJournal.Id,
                        JournalCode = relJournal.JournalCode,
                        CreatedAt = now,
                        CompletedAt = now
                    };
                    await _unitOfWork.AuctionTransactions.AddAsync(sellerRelTx, cancellationToken);
                }
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            if (_redisCache != null)
            {
                await _redisCache.SyncWalletBalanceAsync(auction.AuthorId, sellerWallet.AvailableBalance, sellerWallet.LockedBalance, cancellationToken);
                await _redisCache.SyncWalletBalanceAsync(request.UserId, winnerWallet.AvailableBalance, winnerWallet.LockedBalance, cancellationToken);
            }

            // Bắn thông báo cho Seller kèm số tiền bồi thường
            if (compensationAmount > 0)
            {
                await _notificationService.SendNotificationAsync(
                    userId: auction.AuthorId,
                    type: NotificationType.AUCTION_FAILED,
                    title: $"💰 Nhận đền bù {compensationAmount:N0}đ phiên {auction.AuctionCode}",
                    content: $"Người thắng đã từ bỏ quyền mua SIM {auction.SimNumber?.PhoneNumber}. Bạn đã nhận {compensationAmount:N0} VNĐ (50% tiền cọc) vào ví. Phiên đấu giá kết thúc.",
                    referenceType: "Auction",
                    referenceId: auction.Id,
                    sendEmail: true,
                    cancellationToken: cancellationToken);
            }

            await _realtimeNotifier.NotifyAuctionFailedAsync(auction.Id, auctionResult.CancelledReason, cancellationToken);

            return new AuctionResultDto
            {
                Id = auctionResult.Id,
                AuctionId = auction.Id,
                WinnerId = null,
                FinalPrice = auctionResult.FinalPrice,
                InitialWinnerId = auctionResult.InitialWinnerId,
                InitialWinningPrice = auctionResult.InitialWinningPrice,
                RunnerUpParticipantId = auctionResult.RunnerUpParticipantId,
                RunnerUpFinalPrice = auctionResult.RunnerUpFinalPrice,
                WinType = AuctionWinType.NONE,
                AuctionResultStatus = auctionResult.AuctionResultStatus,
                CancelledReason = auctionResult.CancelledReason
            };
        }

        // Nhánh hỏi ý kiến Seller
        if (requireSellerApproval)
        {
            var graceMinutes = rule?.PaymentGracePeriodMinutes > 0
                ? rule.PaymentGracePeriodMinutes
                : (rule?.PaymentGracePeriodHours > 0 ? rule.PaymentGracePeriodHours : _auctionDefaults.DefaultPaymentGracePeriodHours) * 60;
            var sellerDeadline = now.AddMinutes(graceMinutes);

            auctionResult.WinnerId = null;
            auctionResult.WinType = AuctionWinType.NONE;
            auctionResult.AuctionResultStatus = AuctionResultStatus.PENDING_SELLER_CONFIRMATION;
            auctionResult.SellerDecisionDeadline = sellerDeadline;
            _unitOfWork.Auctions.UpdateResult(auctionResult);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            if (_redisCache != null)
            {
                await _redisCache.SyncWalletBalanceAsync(auction.AuthorId, sellerWallet.AvailableBalance, sellerWallet.LockedBalance, cancellationToken);
                await _redisCache.SyncWalletBalanceAsync(request.UserId, winnerWallet.AvailableBalance, winnerWallet.LockedBalance, cancellationToken);
            }

            // Lập lịch Job timeout quyết định của Seller vào Redis Delay Queue
            await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
            {
                AuctionId = auction.Id,
                JobType = AuctionDelayJobTypes.SELLER_DECISION_DEADLINE,
                ExecuteAt = sellerDeadline
            }, cancellationToken);

            // Gửi thông báo cho Seller mời xác nhận kèm số tiền đền bù
            await _notificationService.SendNotificationAsync(
                userId: auction.AuthorId,
                type: NotificationType.AUCTION_SELLER_CONFIRMATION_REQUIRED,
                title: $"💰 Nhận đền bù {compensationAmount:N0}đ & Mời bán cho Á quân",
                content: $"Winner phiên {auction.AuctionCode} đã từ bỏ quyền mua. Bạn đã nhận {compensationAmount:N0} VNĐ vào ví. Á quân trả giá {auctionResult.RunnerUpFinalPrice:N0} VNĐ. Bạn có đồng ý bán cho Á quân không?",
                actionUrl: $"/seller/auctions/{auction.Id}/confirm-runner-up",
                referenceType: "Auction",
                referenceId: auction.Id,
                metadata: new { compensation = compensationAmount, runnerUpPrice = auctionResult.RunnerUpFinalPrice, deadline = sellerDeadline },
                sendEmail: true,
                cancellationToken: cancellationToken);

            await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
                auction.Id,
                AuctionResultStatus.PENDING_SELLER_CONFIRMATION.ToString(),
                auctionResult.RunnerUpParticipantId,
                auctionResult.RunnerUpFinalPrice,
                cancellationToken);

            return new AuctionResultDto
            {
                Id = auctionResult.Id,
                AuctionId = auction.Id,
                WinnerId = null,
                FinalPrice = auctionResult.FinalPrice,
                InitialWinnerId = auctionResult.InitialWinnerId,
                InitialWinningPrice = auctionResult.InitialWinningPrice,
                RunnerUpParticipantId = auctionResult.RunnerUpParticipantId,
                RunnerUpFinalPrice = auctionResult.RunnerUpFinalPrice,
                WinType = AuctionWinType.NONE,
                AuctionResultStatus = AuctionResultStatus.PENDING_SELLER_CONFIRMATION
            };
        }

        // Nhánh tự động chuyển cho Runner-Up
        var autoGraceMinutes = rule?.PaymentGracePeriodMinutes > 0
            ? rule.PaymentGracePeriodMinutes
            : (rule?.PaymentGracePeriodHours > 0 ? rule.PaymentGracePeriodHours : _auctionDefaults.DefaultPaymentGracePeriodHours) * 60;
        var runnerUpDeadline = now.AddMinutes(autoGraceMinutes);
        auctionResult.WinnerId = null;
        auctionResult.WinType = AuctionWinType.NONE;
        auctionResult.AuctionResultStatus = AuctionResultStatus.RUNNER_UP_PENDING;
        auctionResult.IsRunnerUpOffered = true;
        auctionResult.RunnerUpPaymentDeadline = runnerUpDeadline;
        _unitOfWork.Auctions.UpdateResult(auctionResult);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (_redisCache != null)
        {
            await _redisCache.SyncWalletBalanceAsync(auction.AuthorId, sellerWallet.AvailableBalance, sellerWallet.LockedBalance, cancellationToken);
            await _redisCache.SyncWalletBalanceAsync(request.UserId, winnerWallet.AvailableBalance, winnerWallet.LockedBalance, cancellationToken);
        }

        await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.RUNNER_UP_DEADLINE,
            ExecuteAt = runnerUpDeadline
        }, cancellationToken);

        // Bắn thông báo mời Runner-Up thanh toán
        runnerUpParticipant ??= await _unitOfWork.Auctions.GetParticipantByIdAsync(auctionResult.RunnerUpParticipantId!.Value, cancellationToken);
        if (runnerUpParticipant != null)
        {
            await _notificationService.SendNotificationAsync(
                userId: runnerUpParticipant.UserAccountId,
                type: NotificationType.AUCTION_RUNNER_UP_OFFERED,
                title: $"🎉 Chúc mừng bạn được trao quyền mua SIM {auction.SimNumber?.PhoneNumber}!",
                content: $"Người thắng phiên {auction.AuctionCode} đã từ bỏ quyền mua. Bạn là Á quân với mức giá {auctionResult.RunnerUpFinalPrice:N0} VNĐ. Vui lòng hoàn tất thanh toán trước {runnerUpDeadline.ToVietnamTimeString("HH:mm dd/MM/yyyy")}.",
                actionUrl: $"/auctions/{auction.Id}/payment",
                referenceType: "Auction",
                referenceId: auction.Id,
                sendEmail: true,
                cancellationToken: cancellationToken);
        }

        // Bắn thông báo bồi thường cho Seller ở nhánh tự động chuyển Á quân
        if (compensationAmount > 0)
        {
            await _notificationService.SendNotificationAsync(
                userId: auction.AuthorId,
                type: NotificationType.SYSTEM_ALERT,
                title: $"💰 Nhận đền bù {compensationAmount:N0}đ & Chuyển quyền mua cho Á quân",
                content: $"Winner phiên {auction.AuctionCode} đã từ bỏ quyền mua. Bạn đã nhận {compensationAmount:N0} VNĐ (50% tiền cọc) vào ví. Hệ thống đang tự động trao quyền mua cho Á quân với giá {auctionResult.RunnerUpFinalPrice:N0} VNĐ.",
                referenceType: "Auction",
                referenceId: auction.Id,
                sendEmail: true,
                cancellationToken: cancellationToken);
        }

        await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
            auction.Id,
            AuctionResultStatus.RUNNER_UP_PENDING.ToString(),
            auctionResult.RunnerUpParticipantId,
            auctionResult.RunnerUpFinalPrice,
            cancellationToken);

        return new AuctionResultDto
        {
            Id = auctionResult.Id,
            AuctionId = auction.Id,
            WinnerId = null,
            FinalPrice = auctionResult.FinalPrice,
            InitialWinnerId = auctionResult.InitialWinnerId,
            InitialWinningPrice = auctionResult.InitialWinningPrice,
            RunnerUpParticipantId = auctionResult.RunnerUpParticipantId,
            RunnerUpFinalPrice = auctionResult.RunnerUpFinalPrice,
            WinType = AuctionWinType.NONE,
            AuctionResultStatus = AuctionResultStatus.RUNNER_UP_PENDING,
            IsRunnerUpOffered = true,
            RunnerUpPaymentDeadline = runnerUpDeadline
        };
    }
}
