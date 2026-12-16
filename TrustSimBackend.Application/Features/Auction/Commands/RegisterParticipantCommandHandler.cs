using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Auction.Commands;

public class RegisterParticipantCommandHandler : IRequestHandler<RegisterParticipantCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILedgerService _ledgerService;
    private readonly IRedisAuctionCacheService? _redisCache;
    private readonly IUserSigningEligibilityService? _signingEligibility;

    public RegisterParticipantCommandHandler(
        IUnitOfWork unitOfWork,
        ILedgerService ledgerService,
        IRedisAuctionCacheService? redisCache = null,
        IUserSigningEligibilityService? signingEligibility = null)
    {
        _unitOfWork = unitOfWork;
        _ledgerService = ledgerService;
        _redisCache = redisCache;
        _signingEligibility = signingEligibility;
    }

    public async Task<bool> Handle(RegisterParticipantCommand request, CancellationToken cancellationToken)
    {
        if (_signingEligibility != null)
        {
            await _signingEligibility.EnsureCanParticipateInAuctionAsync(request.UserId, cancellationToken);
        }

        var auction = await _unitOfWork.Auctions.GetByIdAsync(request.AuctionId, cancellationToken);
        if (auction == null)
        {
            throw new NotFoundException($"Không tìm thấy phiên đấu giá với ID '{request.AuctionId}'.");
        }

        if (auction.AuthorId == request.UserId)
        {
            throw new BadRequestException("Người tạo phiên đấu giá không thể đăng ký tham gia trả giá trong phiên của chính mình.");
        }

        if (auction.AuctionStatus != AuctionStatus.SCHEDULE)
        {
            throw new BadRequestException("Chỉ có thể đặt cọc đăng ký tham gia khi phiên đấu giá chưa bắt đầu (trạng thái SCHEDULE). Phiên đang diễn ra hoặc đã kết thúc không cho phép đăng ký mới.");
        }

        var now = DateTime.UtcNow;
        if (now < auction.RegistrationStartAt)
        {
            throw new BadRequestException("Chưa đến thời gian mở cổng đăng ký đặt cọc cho phiên đấu giá này.");
        }

        if (now > auction.RegistrationEndAt || now >= auction.StartAt)
        {
            throw new BadRequestException("Đã hết thời hạn đăng ký đặt cọc tham gia phiên đấu giá này (phiên đã bắt đầu hoặc quá hạn đăng ký).");
        }

        var depositRequired = auction.AuctionRule?.DepositAmount ?? 0;
        AuctionTransaction? auctionTransaction = null;
        AuctionDeposit? deposit = null;
        Wallet? wallet = null;

        var participant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = request.AuctionId,
            UserAccountId = request.UserId,
            Status = ParticipantStatus.REGISTERED,
            JoinedAt = DateTime.UtcNow
        };

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await _unitOfWork.AcquireUserAuctionEntryLockAsync(request.UserId, cancellationToken);

            var existing = await _unitOfWork.Auctions.GetParticipantAsync(request.AuctionId, request.UserId, cancellationToken);
            if (existing != null)
            {
                throw new BadRequestException("Bạn đã đăng ký tham gia phiên đấu giá này rồi.");
            }

            // Chặn tuyệt đối Mua–Mua: 1 ví chỉ được tham gia tối đa 1 phiên mua tại cùng thời điểm (từ SCHEDULE tới trước khi nộp đủ tiền vào PendingSignature)
            var hasActiveBuyerCommitment = await _unitOfWork.Auctions.HasActiveBuyerCommitmentAsync(
                request.UserId,
                excludeAuctionId: auction.Id,
                cancellationToken);

            if (hasActiveBuyerCommitment)
            {
                throw new BadRequestException("Bạn đang tham gia mua hoặc chờ thanh toán ở một phiên đấu giá khác. Vui lòng hoàn tất thanh toán (chuyển sang bước ký hợp đồng) hoặc chờ phiên đó kết thúc trước khi đăng ký phiên mới.");
            }

            // Luôn kiểm tra trạng thái ví bất kể mức cọc bằng 0 hay lớn hơn 0
            wallet = await _unitOfWork.Wallets.GetByUserIdAsync(request.UserId, cancellationToken);
            if (wallet == null)
            {
                throw new NotFoundException("Không tìm thấy ví tiền của người dùng. Vui lòng liên hệ bộ phận hỗ trợ.");
            }

            if (wallet.WalletStatus == WalletStatus.LOCKED)
            {
                throw new BadRequestException(wallet.BuildFriendlyLockedMessage());
            }

            if (wallet.WalletStatus != WalletStatus.ACTIVE)
            {
                throw new BadRequestException("Ví tiền của bạn đang bị đóng băng (đang tham gia phiên đấu giá mua/chờ thanh toán hoặc bị quản trị viên đóng băng). Không thể đăng ký tham gia phiên mới.");
            }

            if (depositRequired > 0)
            {
                if (wallet.AvailableBalance < depositRequired)
                {
                    throw new BadRequestException(
                        $"Số dư khả dụng ({wallet.AvailableBalance:N0} VNĐ) không đủ để đặt cọc tham gia ({depositRequired:N0} VNĐ). Vui lòng nạp thêm tiền vào ví.");
                }

                var balanceBefore = wallet.AvailableBalance;
                var depositId = Guid.NewGuid();

                // Ghi nhận chứng từ sổ cái kép AUCTION_DEPOSIT_LOCK (Nợ 2010 USER_AVAILABLE / Có 2020 USER_LOCKED)
                var journal = await _ledgerService.PostAuctionDepositLockAsync(
                    wallet.Id,
                    depositRequired,
                    depositId,
                    cancellationToken);

                auctionTransaction = new AuctionTransaction
                {
                    Id = Guid.NewGuid(),
                    WalletId = wallet.Id,
                    AuctionId = auction.Id,
                    AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK,
                    TransactionStatus = TransactionStatus.COMPLETED,
                    Amount = depositRequired,
                    BalanceBefore = balanceBefore,
                    BalanceAfter = wallet.AvailableBalance,
                    LedgerJournalId = journal.Id,
                    JournalCode = journal.JournalCode,
                    CreatedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow
                };

                deposit = new AuctionDeposit
                {
                    Id = depositId,
                    ParticipantId = participant.Id,
                    DepositCode = $"DEP-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}",
                    DepositAmount = depositRequired,
                    DepositType = DepositType.INITIAL,
                    DepositStatus = DepositStatus.LOCKED,
                    AuctionTransactionId = auctionTransaction.Id,
                    AuctionTransaction = auctionTransaction
                };

                participant.Deposits.Add(deposit);
            }

            await _unitOfWork.Auctions.AddParticipantAsync(participant, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        if (_redisCache != null)
        {
            wallet ??= await _unitOfWork.Wallets.GetByUserIdAsync(request.UserId, cancellationToken);
            await _redisCache.SyncParticipantRegistrationAsync(
                auction.Id,
                participant,
                depositRequired,
                wallet,
                cancellationToken);
            if (wallet != null)
            {
                await _redisCache.SyncWalletBalanceAsync(request.UserId, wallet.AvailableBalance, wallet.LockedBalance, cancellationToken);
            }
        }

        return true;
    }
}
