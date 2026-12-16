using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.DTOs.Responses;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Auction.Commands;

public class AcceptRunnerUpOfferCommandHandler : IRequestHandler<AcceptRunnerUpOfferCommand, AuctionResultDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuctionRealtimeNotifier _realtimeNotifier;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly INotificationService _notificationService;
    private readonly IAuctionSettlementScopeFactory? _settlementScopes;
    private readonly ILedgerService? _ledgerService;
    private readonly IRedisAuctionCacheService? _redisCache;

    public AcceptRunnerUpOfferCommandHandler(
        IUnitOfWork unitOfWork,
        IAuctionRealtimeNotifier realtimeNotifier,
        IAuctionDelayQueueService delayQueue,
        INotificationService notificationService,
        IAuctionSettlementScopeFactory? settlementScopes = null,
        ILedgerService? ledgerService = null,
        IRedisAuctionCacheService? redisCache = null)
    {
        _unitOfWork = unitOfWork;
        _realtimeNotifier = realtimeNotifier;
        _delayQueue = delayQueue;
        _notificationService = notificationService;
        _settlementScopes = settlementScopes;
        _ledgerService = ledgerService;
        _redisCache = redisCache;
    }

    public async Task<AuctionResultDto> Handle(AcceptRunnerUpOfferCommand request, CancellationToken cancellationToken)
    {
        IAuctionSettlementScope? settlement = null;
        var beganManualTx = false;
        if (_settlementScopes != null)
        {
            settlement = await _settlementScopes.BeginAsync(request.AuctionId, cancellationToken);
        }
        else
        {
            await _unitOfWork.BeginTransactionAsync(cancellationToken);
            beganManualTx = true;
        }

        try
        {
            await _unitOfWork.AcquireUserAuctionEntryLockAsync(request.UserId, cancellationToken);

            var auction = await _unitOfWork.Auctions.GetByIdAsync(request.AuctionId, cancellationToken);
            if (auction == null)
            {
                throw new NotFoundException($"Không tìm thấy phiên đấu giá với ID '{request.AuctionId}'.");
            }

            var participant = await _unitOfWork.Auctions.GetParticipantAsync(request.AuctionId, request.UserId, cancellationToken);
            if (participant == null || participant.Status != ParticipantStatus.RUNNER_UP)
            {
                throw new ForbiddenAccessException("Bạn không phải là Người về nhì được nhận quyền mua trong phiên này.");
            }

            var auctionResult = await _unitOfWork.Auctions.GetResultByAuctionIdAsync(auction.Id, cancellationToken);
            if (auctionResult == null || auctionResult.AuctionResultStatus != AuctionResultStatus.RUNNER_UP_PENDING)
            {
                throw new BadRequestException("Phiên đấu giá không ở trạng thái chờ Người về nhì xác nhận mua.");
            }

            var wallet = await _unitOfWork.Wallets.GetByUserIdAsync(request.UserId, cancellationToken);
            if (wallet == null)
            {
                throw new NotFoundException("Không tìm thấy ví tiền của người dùng.");
            }

            if (wallet.WalletStatus == WalletStatus.LOCKED)
            {
                throw new BadRequestException(wallet.BuildFriendlyLockedMessage());
            }

            if (wallet.WalletStatus != WalletStatus.ACTIVE)
            {
                throw new BadRequestException("Ví tiền của bạn đang bị đóng băng (đang tham gia đấu giá mua hoặc bị quản trị viên đóng băng). Không thể nhận quyền mua Á quân.");
            }

            // Chặn Mua–Mua: Á quân không thể nhận quyền mua nếu đang tham gia mua/chờ thanh toán ở phiên khác
            var hasOtherBuyerCommitment = await _unitOfWork.Auctions.HasActiveBuyerCommitmentAsync(
                request.UserId,
                excludeAuctionId: auction.Id,
                cancellationToken);
            if (hasOtherBuyerCommitment)
            {
                throw new BadRequestException("Bạn đang tham gia mua hoặc chờ thanh toán ở một phiên đấu giá khác. Vui lòng hoàn tất phiên đó trước khi nhận quyền mua Á quân.");
            }

            // Lấy danh sách lượt đặt giá của phiên
            var allBids = await _unitOfWork.Bids.GetBidsByAuctionIdAsync(auction.Id, top: 100, cancellationToken);
            var runnerUpBid = allBids.FirstOrDefault(b => b.ParticipantId == participant.Id);

            // Lấy mức giá của Người về nhì từ RunnerUpFinalPrice (mức giá Bid cuối của chính họ, không ép theo giá người thắng)
            decimal priceToPay;
            if (auctionResult.RunnerUpFinalPrice.HasValue && auctionResult.RunnerUpFinalPrice > 0)
            {
                priceToPay = auctionResult.RunnerUpFinalPrice.Value;
            }
            else
            {
                if (runnerUpBid == null)
                {
                    throw new BadRequestException("Không tìm thấy lịch sử trả giá của Người về nhì.");
                }
                priceToPay = runnerUpBid.BidAmount;
            }

            var now = DateTime.UtcNow;

            // Tái khóa tiền cọc còn thiếu (bịt lỗ hổng bùng kèo 0đ do cọc Á quân đã được hoàn khi kết thúc phiên)
            var depositRequired = auction.AuctionRule?.DepositAmount ?? 0m;
            var existingLockedSum = participant.Deposits
                .Where(d => d.DepositStatus == DepositStatus.LOCKED)
                .Sum(d => d.DepositAmount);
            var deltaDepositToLock = Math.Max(0m, depositRequired - existingLockedSum);

            AuctionDeposit? reLockDeposit = null;
            AuctionTransaction? reLockTx = null;
            if (deltaDepositToLock > 0m)
            {
                if (wallet.AvailableBalance < deltaDepositToLock)
                {
                    throw new BadRequestException(
                        $"Số dư khả dụng ({wallet.AvailableBalance:N0} VNĐ) không đủ để tái khóa tiền cọc nhận quyền mua Á quân ({deltaDepositToLock:N0} VNĐ). Vui lòng nạp thêm tiền vào ví.");
                }

                if (_ledgerService != null)
                {
                    var balanceBefore = wallet.AvailableBalance;
                    var reLockDepositId = Guid.NewGuid();
                    var journal = await _ledgerService.PostAuctionDepositLockAsync(
                        wallet.Id,
                        deltaDepositToLock,
                        reLockDepositId,
                        cancellationToken);

                    reLockTx = new AuctionTransaction
                    {
                        Id = Guid.NewGuid(),
                        WalletId = wallet.Id,
                        AuctionId = auction.Id,
                        AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK,
                        TransactionStatus = TransactionStatus.COMPLETED,
                        Amount = deltaDepositToLock,
                        BalanceBefore = balanceBefore,
                        BalanceAfter = wallet.AvailableBalance,
                        LedgerJournalId = journal.Id,
                        JournalCode = journal.JournalCode,
                        CreatedAt = now,
                        CompletedAt = now
                    };

                    reLockDeposit = new AuctionDeposit
                    {
                        Id = reLockDepositId,
                        ParticipantId = participant.Id,
                        DepositCode = $"DEP-RU-{now:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}",
                        DepositAmount = deltaDepositToLock,
                        DepositType = DepositType.INITIAL,
                        DepositStatus = DepositStatus.LOCKED,
                        AuctionTransactionId = reLockTx.Id,
                        AuctionTransaction = reLockTx
                    };
                }
            }

            var paymentGraceMinutes = auction.AuctionRule?.PaymentGracePeriodMinutes > 0
                ? auction.AuctionRule.PaymentGracePeriodMinutes
                : (auction.AuctionRule?.PaymentGracePeriodHours > 0 ? auction.AuctionRule.PaymentGracePeriodHours * 60 : 24 * 60);
            var paymentGraceHours = Math.Max(1, (int)Math.Ceiling(paymentGraceMinutes / 60.0));
            var paymentDeadline = now.AddMinutes(paymentGraceMinutes);

            // 1. Cập nhật tư cách người tham gia của Người về nhì thành WON
            participant.Status = ParticipantStatus.WON;
            _unitOfWork.Auctions.UpdateParticipant(participant);

            if (reLockDeposit != null && reLockTx != null)
            {
                await _unitOfWork.AuctionTransactions.AddAsync(reLockTx, cancellationToken);
                await _unitOfWork.Auctions.AddDepositAsync(reLockDeposit, cancellationToken);
            }

            // Đóng băng ví Á quân suốt giai đoạn chờ thanh toán PENDING_PAYMENT cho tới khi nộp đủ tiền sang PendingSignature
            wallet.WalletStatus = WalletStatus.FROZEN;
            wallet.FrozenAt = now;
            wallet.FrozenReason = $"Đang chờ thanh toán nhận quyền mua Á quân phiên {auction.AuctionCode}.";
            wallet.UpdatedDate = now;
            _unitOfWork.Wallets.Update(wallet);

            // 2. Cập nhật Bid của Runner-Up thành WINNING
            if (runnerUpBid != null)
            {
                runnerUpBid.Status = BidStatus.WINNING;
                _unitOfWork.Bids.Update(runnerUpBid);
            }

            // 3. Cập nhật giá hiện tại của Auction thành giá mua thực tế của Runner-Up
            auction.CurrentPrice = priceToPay;
            _unitOfWork.Auctions.Update(auction);

            // 4. Cập nhật kết quả đấu giá: Runner-up trở thành người thắng, chuyển sang chờ thanh toán (PENDING_PAYMENT)
            auctionResult.WinnerId = participant.Id;
            auctionResult.FinalPrice = priceToPay;
            auctionResult.WinType = AuctionWinType.RUNNER_UP_TAKEOVER;
            auctionResult.AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT;
            auctionResult.PaymentDeadline = paymentDeadline;
            auctionResult.RunnerUpPaymentDeadline = paymentDeadline;
            _unitOfWork.Auctions.UpdateResult(auctionResult);

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            if (settlement != null)
            {
                await settlement.CommitAsync(cancellationToken);
            }
            else if (beganManualTx)
            {
                await _unitOfWork.CommitTransactionAsync(cancellationToken);
            }

            if (_redisCache != null)
            {
                await _redisCache.SyncWalletBalanceAsync(request.UserId, wallet.AvailableBalance, wallet.LockedBalance, cancellationToken);
            }

            // 5. Hủy deadline Á quân trong Delay Queue và nạp deadline thanh toán mới
            await _delayQueue.CancelJobAsync(auction.Id, AuctionDelayJobTypes.RUNNER_UP_DEADLINE, cancellationToken);
            await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
            {
                AuctionId = auction.Id,
                JobType = AuctionDelayJobTypes.PAYMENT_DEADLINE,
                ExecuteAt = paymentDeadline,
                ExtraData = participant.Id.ToString()
            }, cancellationToken);

            // 6. Gửi thông báo cho Á quân và Seller
            var simPhone = auction.SimNumber?.PhoneNumber ?? "SIM";

            await _notificationService.SendNotificationAsync(
                userId: participant.UserAccountId,
                type: NotificationType.AUCTION_WON,
                title: $"🎉 Chấp nhận quyền mua SIM {simPhone} thành công!",
                content: $"Bạn đã đồng ý nhận quyền mua SIM {simPhone} với mức giá {priceToPay:N0} VNĐ. Vui lòng nạp tiền vào ví và hoàn tất thanh toán ký quỹ Escrow trước {paymentDeadline:dd/MM/yyyy HH:mm} để tiến hành ký kết hợp đồng.",
                actionUrl: $"/auctions/{auction.Id}/payment",
                referenceType: "Auction",
                referenceId: auction.Id,
                sendEmail: true,
                cancellationToken: cancellationToken);

            await _notificationService.SendNotificationAsync(
                userId: auction.AuthorId,
                type: NotificationType.SYSTEM_ALERT,
                title: $"📢 Người về nhì đã đồng ý mua SIM {simPhone}!",
                content: $"Người về nhì trong phiên {auction.AuctionCode} đã đồng ý mua SIM với mức giá {priceToPay:N0} VNĐ. Người mua có {paymentGraceHours} giờ để hoàn tất nạp tiền và thanh toán ký quỹ.",
                actionUrl: $"/auctions/{auction.Id}",
                referenceType: "Auction",
                referenceId: auction.Id,
                sendEmail: true,
                cancellationToken: cancellationToken);

            var resultDto = new AuctionResultDto
            {
                Id = auctionResult.Id,
                AuctionId = auction.Id,
                WinnerId = participant.Id,
                WinnerUserName = participant.UserAccount?.UserName,
                FinalPrice = priceToPay,
                InitialWinnerId = auctionResult.InitialWinnerId,
                InitialWinningPrice = auctionResult.InitialWinningPrice,
                RunnerUpParticipantId = auctionResult.RunnerUpParticipantId,
                RunnerUpFinalPrice = auctionResult.RunnerUpFinalPrice,
                WinType = AuctionWinType.RUNNER_UP_TAKEOVER,
                AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT,
                PaymentDeadline = paymentDeadline,
                SettledAt = auctionResult.SettledAt
            };

            await _realtimeNotifier.NotifyAuctionStatusChangedAsync(
                auction.Id,
                AuctionResultStatus.PENDING_PAYMENT.ToString(),
                participant.Id,
                priceToPay,
                cancellationToken);

            return resultDto;
        }
        catch
        {
            if (beganManualTx)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            }
            throw;
        }
        finally
        {
            if (settlement != null)
            {
                await settlement.DisposeAsync();
            }
        }
    }
}
