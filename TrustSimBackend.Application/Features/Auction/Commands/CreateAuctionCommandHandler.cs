using MediatR;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.DTOs.Responses;
using TrustSimBackend.Application.Features.Auction.Factory;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Application.Features.Auction.Commands;

public class CreateAuctionCommandHandler : IRequestHandler<CreateAuctionCommand, AuctionDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly AuctionFactory _auctionFactory;
    private readonly IAuctionRealtimeNotifier _realtimeNotifier;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly ILedgerService _ledgerService;
    private readonly SellerDepositSettings _depositSettings;
    private readonly IUserSigningEligibilityService? _signingEligibility;
    private readonly IRedisAuctionCacheService? _redisCache;

    public CreateAuctionCommandHandler(
        IUnitOfWork unitOfWork,
        AuctionFactory auctionFactory,
        IAuctionRealtimeNotifier realtimeNotifier,
        IAuctionDelayQueueService delayQueue,
        ILedgerService ledgerService,
        IOptions<SellerDepositSettings> depositOptions,
        IUserSigningEligibilityService? signingEligibility = null,
        IRedisAuctionCacheService? redisCache = null)
    {
        _unitOfWork = unitOfWork;
        _auctionFactory = auctionFactory;
        _realtimeNotifier = realtimeNotifier;
        _delayQueue = delayQueue;
        _ledgerService = ledgerService;
        _depositSettings = depositOptions.Value;
        _signingEligibility = signingEligibility;
        _redisCache = redisCache;
    }

    public async Task<AuctionDto> Handle(CreateAuctionCommand request, CancellationToken cancellationToken)
    {
        if (_signingEligibility != null)
        {
            await _signingEligibility.EnsureCanParticipateInAuctionAsync(request.AuthorId, cancellationToken);
        }

        var sim = await _unitOfWork.SimNumbers.GetByIdAsync(request.SimNumberId, cancellationToken);
        if (sim == null)
        {
            throw new NotFoundException($"Không tìm thấy số SIM với ID '{request.SimNumberId}'.");
        }

        if (sim.SimStatus == SimStatus.SUSPENDED)
        {
            throw new BadRequestException("Số SIM này đang bị đình chỉ hoạt động, không thể tạo phiên đấu giá.");
        }

        // Xác thực chủ sở hữu đang hoạt động và hồ sơ xác minh SIM của chính người gọi API
        var activeOwnerships = _unitOfWork.SimOwnerships != null
            ? (await _unitOfWork.SimOwnerships.GetActiveOwnershipsBySimNumberIdAsync(sim.Id, cancellationToken))?.ToList() ?? new()
            : new();
        if (activeOwnerships.Count == 0 && _unitOfWork.SimOwnerships != null)
        {
            var singleActive = await _unitOfWork.SimOwnerships.GetActiveOwnershipBySimNumberIdAsync(sim.Id, cancellationToken);
            if (singleActive != null) activeOwnerships.Add(singleActive);
        }

        var currentOwnership = activeOwnerships.FirstOrDefault(o => o.UserAccountId == request.AuthorId);
        if (currentOwnership == null)
        {
            throw new ForbiddenAccessException("Bạn không phải chủ sở hữu hiện tại của số SIM này nên không thể tạo phiên đấu giá.");
        }

        if (_unitOfWork.SimVerifications != null)
        {
            var verifications = await _unitOfWork.SimVerifications.GetByOwnershipIdAsync(currentOwnership.Id, cancellationToken);
            if (verifications == null || !verifications.Any(v => v.VerificationStatus == VerificationStatus.VERIFIED))
            {
                throw new BadRequestException("Số SIM này chưa được xác thực chính chủ nên chưa thể tạo phiên đấu giá.");
            }
        }

        if (await _unitOfWork.Auctions.ExistsActiveAuctionForSimAsync(sim.Id, cancellationToken))
        {
            throw new BadRequestException("Số SIM này hiện đang có phiên đấu giá hoạt động.");
        }

        if (_unitOfWork.TradeTransactions != null
            && await _unitOfWork.TradeTransactions.HasActiveTradeOrDisputeHoldForSimAsync(sim.Id, null, cancellationToken))
        {
            throw new BadRequestException("Số SIM này đang trong quá trình chuyển nhượng hoặc tạm giữ do tranh chấp, chưa thể tạo phiên đấu giá.");
        }

        if (sim.SimStatus != SimStatus.AVAILABLE)
        {
            throw new BadRequestException($"Số SIM này đang ở trạng thái '{sim.SimStatus}', không sẵn sàng để tạo phiên đấu giá.");
        }

        // Kiểm tra và tính toán tiền cọc Người Bán (Seller Listing Deposit) tại Server: Clamp(StartingPrice * Rate, Min, Max)
        var depositRate = _depositSettings.DepositRate;
        var rawDeposit = Math.Round(request.StartingPrice * depositRate);
        var sellerDeposit = Math.Clamp(rawDeposit, _depositSettings.MinDepositAmount, _depositSettings.MaxDepositAmount);

        AuctionEntity auction;
        Wallet? sellerWallet;

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await _unitOfWork.AcquireUserAuctionEntryLockAsync(request.AuthorId, cancellationToken);

            sellerWallet = await _unitOfWork.Wallets.GetByUserIdAsync(request.AuthorId, cancellationToken);
            if (sellerWallet == null)
            {
                throw new NotFoundException("Không tìm thấy ví tiền của người bán.");
            }

            if (sellerWallet.WalletStatus == WalletStatus.LOCKED)
            {
                throw new BadRequestException(sellerWallet.BuildFriendlyLockedMessage());
            }

            if (sellerWallet.WalletStatus != WalletStatus.ACTIVE)
            {
                throw new BadRequestException("Ví tiền của bạn đang bị đóng băng (đang tham gia đấu giá mua/chờ thanh toán hoặc bị quản trị viên đóng băng). Vui lòng hoàn tất thanh toán phiên mua sang bước ký hợp đồng để ví hoạt động trở lại trước khi tạo phiên bán mới.");
            }

            if (sellerWallet.AvailableBalance < sellerDeposit)
            {
                throw new BadRequestException(
                    $"Số dư khả dụng trong ví ({sellerWallet.AvailableBalance:N0} VNĐ) không đủ để tạm khóa cọc cam kết bán ({sellerDeposit:N0} VNĐ). Vui lòng nạp thêm tiền vào ví.");
            }

            var auctionCode = $"AUC-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}";
            while (await _unitOfWork.Auctions.ExistsByCodeAsync(auctionCode, cancellationToken))
            {
                auctionCode = $"AUC-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}";
            }

            auction = _auctionFactory.Create(request, auctionCode, request.AuthorId);
            if (auction.AuctionRule != null)
            {
                auction.AuctionRule.SellerDepositAmount = sellerDeposit;
            }

            sim.SimStatus = SimStatus.IN_AUCTION;

            // Khóa cọc Seller vào Sổ cái kép (Seller giữ WalletStatus = ACTIVE, tiền cọc bán tách riêng vào LockedBalance)
            var balanceBefore = sellerWallet.AvailableBalance;
            var journal = await _ledgerService.PostSellerListingDepositLockAsync(sellerWallet.Id, sellerDeposit, auction.Id, cancellationToken);

            var depositTx = new AuctionTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = sellerWallet.Id,
                AuctionId = auction.Id,
                AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = sellerDeposit,
                BalanceBefore = balanceBefore,
                BalanceAfter = sellerWallet.AvailableBalance,
                LedgerJournalId = journal.Id,
                JournalCode = journal.JournalCode,
                CreatedAt = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow
            };
            await _unitOfWork.AuctionTransactions.AddAsync(depositTx, cancellationToken);

            await _unitOfWork.Auctions.AddAsync(auction, cancellationToken);
            _unitOfWork.SimNumbers.Update(sim);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        if (_redisCache != null && sellerWallet != null)
        {
            await _redisCache.SyncWalletBalanceAsync(request.AuthorId, sellerWallet.AvailableBalance, sellerWallet.LockedBalance, cancellationToken);
        }

        // Đẩy tác vụ Pre-Warm (StartAt - 5s) và kích hoạt phiên vào Redis ZSET Delay Queue
        var nowUtc = DateTime.UtcNow;
        var preWarmAt = auction.StartAt.AddSeconds(-5);
        if (auction.StartAt > nowUtc.AddSeconds(1))
        {
            await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
            {
                AuctionId = auction.Id,
                JobType = AuctionDelayJobTypes.AUCTION_PRE_WARM,
                ExecuteAt = preWarmAt > nowUtc ? preWarmAt : nowUtc
            }, cancellationToken);
        }

        await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.AUCTION_START,
            ExecuteAt = auction.StartAt
        }, cancellationToken);

        var dto = new AuctionDto
        {
            Id = auction.Id,
            AuctionCode = auction.AuctionCode,
            AuctionType = auction.AuctionType,
            AuctionStatus = auction.AuctionStatus,
            StartingPrice = auction.StartingPrice,
            CurrentPrice = auction.CurrentPrice,
            ReservePrice = auction.ReservePrice,
            StartAt = auction.StartAt,
            EndAt = auction.EndAt,
            RegistrationStartAt = auction.RegistrationStartAt,
            RegistrationEndAt = auction.RegistrationEndAt,
            AuthorId = auction.AuthorId,
            SimNumberId = auction.SimNumberId,
            SimPhoneNumber = sim.PhoneNumber,
            CarrierName = sim.PhonePrefix?.SimCarrier?.CarrierName ?? string.Empty,
            RequireMinTwoParticipants = auction.AuctionRule?.RequireMinTwoParticipants ?? false,
            ServerUtcNow = nowUtc
        };

        // Bắn sự kiện realtime tới trang danh sách /auctions
        await _realtimeNotifier.NotifyNewAuctionCreatedAsync(dto, cancellationToken);

        return dto;
    }
}
