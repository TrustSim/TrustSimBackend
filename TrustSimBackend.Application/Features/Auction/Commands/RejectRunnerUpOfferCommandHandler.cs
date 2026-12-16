using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Auction.Commands;

public class RejectRunnerUpOfferCommandHandler : IRequestHandler<RejectRunnerUpOfferCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILedgerService _ledgerService;
    private readonly INotificationService _notificationService;
    private readonly IAuctionRealtimeNotifier _realtimeNotifier;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly ISellerListingDepositService? _sellerDepositService;
    private readonly IRedisAuctionCacheService? _redisCache;

    public RejectRunnerUpOfferCommandHandler(
        IUnitOfWork unitOfWork,
        ILedgerService ledgerService,
        INotificationService notificationService,
        IAuctionRealtimeNotifier realtimeNotifier,
        IAuctionDelayQueueService delayQueue,
        ISellerListingDepositService? sellerDepositService = null,
        IRedisAuctionCacheService? redisCache = null)
    {
        _unitOfWork = unitOfWork;
        _ledgerService = ledgerService;
        _notificationService = notificationService;
        _realtimeNotifier = realtimeNotifier;
        _delayQueue = delayQueue;
        _sellerDepositService = sellerDepositService;
        _redisCache = redisCache;
    }

    public async Task<bool> Handle(RejectRunnerUpOfferCommand request, CancellationToken cancellationToken)
    {
        var auction = await _unitOfWork.Auctions.GetByIdAsync(request.AuctionId, cancellationToken);
        if (auction == null)
        {
            throw new NotFoundException($"Không tìm thấy phiên đấu giá với ID '{request.AuctionId}'.");
        }

        var participant = await _unitOfWork.Auctions.GetParticipantAsync(request.AuctionId, request.UserId, cancellationToken);
        if (participant == null || participant.Status != ParticipantStatus.RUNNER_UP)
        {
            throw new ForbiddenAccessException("Bạn không phải là Người về nhì trong phiên đấu giá này.");
        }

        // Hủy deadline trong Delay Queue
        await _delayQueue.CancelJobAsync(auction.Id, AuctionDelayJobTypes.RUNNER_UP_DEADLINE, cancellationToken);

        var now = DateTime.UtcNow;

        // Trả SIM về AVAILABLE
        var sim = await _unitOfWork.SimNumbers.GetByIdAsync(auction.SimNumberId, cancellationToken);
        if (sim != null)
        {
            sim.SimStatus = SimStatus.AVAILABLE;
            _unitOfWork.SimNumbers.Update(sim);
        }

        // Hoàn cọc cho Runner-Up nếu còn giữ
        var runnerUpDeposit = participant.Deposits.FirstOrDefault(d => d.DepositStatus == DepositStatus.LOCKED);
        var runnerUpWallet = await _unitOfWork.Wallets.GetByUserIdAsync(participant.UserAccountId, cancellationToken);
        if (runnerUpDeposit != null && runnerUpWallet != null && runnerUpWallet.LockedBalance >= runnerUpDeposit.DepositAmount)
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
                AuctionId = auction.Id,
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
            await _unitOfWork.AuctionTransactions.AddAsync(refundTx, cancellationToken);
        }

        var auctionResult = await _unitOfWork.Auctions.GetResultByAuctionIdAsync(auction.Id, cancellationToken);
        if (auctionResult != null)
        {
            auctionResult.WinnerId = null;
            auctionResult.WinType = AuctionWinType.NONE;
            auctionResult.AuctionResultStatus = AuctionResultStatus.FAILED;
            auctionResult.CancelledAt = now;
            auctionResult.CancelledReason = "Người về nhì đã từ chối nhận quyền mua SIM.";
            _unitOfWork.Auctions.UpdateResult(auctionResult);
        }

        participant.Status = ParticipantStatus.LOST;
        _unitOfWork.Auctions.UpdateParticipant(participant);

        // Hoàn cọc cam kết bán cho Người bán một cách idempotent khi Á quân từ chối mua SIM
        Wallet? sellerWallet = null;
        if (auction.AuctionRule?.SellerDepositAmount > 0)
        {
            sellerWallet = await _unitOfWork.Wallets.GetByUserIdAsync(auction.AuthorId, cancellationToken);
            var sellerDeposit = auction.AuctionRule.SellerDepositAmount;
            if (_sellerDepositService != null)
            {
                await _sellerDepositService.TryReleaseSellerListingDepositAsync(
                    sellerWallet,
                    auction.Id,
                    sellerDeposit,
                    now,
                    cancellationToken);
            }
            else if (sellerWallet != null && sellerWallet.LockedBalance >= sellerDeposit)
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
            if (sellerWallet != null)
            {
                await _redisCache.SyncWalletBalanceAsync(auction.AuthorId, sellerWallet.AvailableBalance, sellerWallet.LockedBalance, cancellationToken);
            }
            if (runnerUpWallet != null)
            {
                await _redisCache.SyncWalletBalanceAsync(participant.UserAccountId, runnerUpWallet.AvailableBalance, runnerUpWallet.LockedBalance, cancellationToken);
            }
        }

        // Gửi thông báo cho Seller và Runner-Up
        await _notificationService.SendNotificationAsync(
            userId: auction.AuthorId,
            type: NotificationType.AUCTION_FAILED,
            title: $"ℹ️ Á quân từ chối mua SIM {sim?.PhoneNumber}",
            content: $"Người về nhì đã từ chối nhận quyền mua SIM phiên {auction.AuctionCode}. Phiên đấu giá kết thúc không thành công và SIM đã được chuyển về trạng thái Sẵn sàng.",
            referenceType: "Auction",
            referenceId: auction.Id,
            sendEmail: true,
            cancellationToken: cancellationToken);

        await _notificationService.SendNotificationAsync(
            userId: participant.UserAccountId,
            type: NotificationType.AUCTION_DEPOSIT_REFUNDED,
            title: $"ℹ️ Đã từ chối quyền mua SIM {sim?.PhoneNumber}",
            content: $"Bạn đã từ chối mua SIM phiên {auction.AuctionCode}. Tiền cọc {runnerUpDeposit?.DepositAmount:N0} VNĐ của bạn đã được giải phóng hoàn trả đầy đủ.",
            referenceType: "Auction",
            referenceId: auction.Id,
            cancellationToken: cancellationToken);

        await _realtimeNotifier.NotifyAuctionFailedAsync(
            auction.Id,
            "Người về nhì đã từ chối nhận quyền mua SIM. Phiên đấu giá kết thúc thất bại.",
            cancellationToken);

        return true;
    }
}
