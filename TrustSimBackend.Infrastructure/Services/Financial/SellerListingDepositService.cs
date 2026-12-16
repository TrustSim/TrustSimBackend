using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Services.Financial;

/// <summary>
/// Triển khai <see cref="ISellerListingDepositService"/> dựa trên <see cref="IUnitOfWork"/> và <see cref="ILedgerService"/>.
/// Bảo đảm tính idempotent tuyệt đối bằng chứng từ SELLER-LOCK-{auctionId}, SELLER-REL-{auctionId} và SELLER-FORFEIT-{tradeId}.
/// </summary>
public sealed class SellerListingDepositService : ISellerListingDepositService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILedgerService _ledgerService;
    private readonly AuctionDefaultSettings _auctionDefaults;
    private readonly ILogger<SellerListingDepositService> _logger;

    public SellerListingDepositService(
        IUnitOfWork unitOfWork,
        ILedgerService ledgerService,
        IOptions<AuctionDefaultSettings> auctionDefaultOptions,
        ILogger<SellerListingDepositService> logger)
    {
        _unitOfWork = unitOfWork;
        _ledgerService = ledgerService;
        _auctionDefaults = auctionDefaultOptions.Value;
        _logger = logger;
    }

    private async Task<bool> CanSettleAsync(
        Wallet? sellerWallet,
        Guid auctionId,
        decimal sellerDeposit,
        string targetIdempotencyKey,
        CancellationToken cancellationToken)
    {
        if (sellerDeposit <= 0 || sellerWallet == null)
        {
            return false;
        }

        if (sellerWallet.LockedBalance < sellerDeposit)
        {
            _logger.LogWarning(
                "[SellerListingDepositService] Bỏ qua xử lý cọc cam kết bán cho phiên {AuctionId}: Ví Seller {WalletId} chỉ còn {LockedBalance:N0} VNĐ phong tỏa (< {DepositAmount:N0} VNĐ).",
                auctionId, sellerWallet.Id, sellerWallet.LockedBalance, sellerDeposit);
            return false;
        }

        var lockJournal = await _unitOfWork.LedgerJournals.GetByIdempotencyKeyAsync($"SELLER-LOCK-{auctionId}", cancellationToken);
        var auctionTxs = await _unitOfWork.AuctionTransactions.GetByAuctionIdAsync(auctionId, cancellationToken);

        var hasLockRecord = lockJournal != null
            || auctionTxs.Any(t => t.WalletId == sellerWallet.Id && t.AuctionTransactionType == AuctionTransactionType.AUCTION_DEPOSIT_LOCK);

        if (!hasLockRecord)
        {
            _logger.LogWarning(
                "[SellerListingDepositService] Bỏ qua xử lý cọc cam kết bán cho phiên {AuctionId}: Không tìm thấy chứng từ khóa cọc ban đầu của Seller {WalletId}.",
                auctionId, sellerWallet.Id);
            return false;
        }

        var releaseKey = $"SELLER-REL-{auctionId}";
        var targetJournal = await _unitOfWork.LedgerJournals.GetByIdempotencyKeyAsync(targetIdempotencyKey, cancellationToken);
        var releaseJournal = targetIdempotencyKey == releaseKey
            ? targetJournal
            : await _unitOfWork.LedgerJournals.GetByIdempotencyKeyAsync(releaseKey, cancellationToken);

        var alreadySettled = targetJournal != null
            || releaseJournal != null
            || auctionTxs.Any(t => t.WalletId == sellerWallet.Id
                && (t.AuctionTransactionType == AuctionTransactionType.AUCTION_DEPOSIT_RELEASED
                    || t.AuctionTransactionType == AuctionTransactionType.AUCTION_DEPOSIT_FORFEITED));

        if (alreadySettled)
        {
            _logger.LogInformation(
                "[SellerListingDepositService] Chứng từ cọc cam kết bán phiên {AuctionId} đã được xử lý trước đó ({Key}), bỏ qua xử lý trùng.",
                auctionId, targetIdempotencyKey);
            return false;
        }

        return true;
    }

    public async Task<bool> TryReleaseSellerListingDepositAsync(
        Wallet? sellerWallet,
        Guid auctionId,
        decimal sellerDeposit,
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSettleAsync(sellerWallet, auctionId, sellerDeposit, $"SELLER-REL-{auctionId}", cancellationToken) || sellerWallet == null)
        {
            return false;
        }

        var relJournal = await _ledgerService.PostSellerListingDepositReleaseAsync(
            sellerWallet.Id,
            sellerDeposit,
            auctionId,
            cancellationToken);

        var releaseTx = new AuctionTransaction
        {
            Id = Guid.NewGuid(),
            WalletId = sellerWallet.Id,
            AuctionId = auctionId,
            AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
            TransactionStatus = TransactionStatus.COMPLETED,
            Amount = sellerDeposit,
            BalanceBefore = sellerWallet.AvailableBalance - sellerDeposit,
            BalanceAfter = sellerWallet.AvailableBalance,
            LedgerJournalId = relJournal.Id,
            JournalCode = relJournal.JournalCode,
            CreatedAt = utcNow,
            CompletedAt = utcNow
        };
        await _unitOfWork.AuctionTransactions.AddAsync(releaseTx, cancellationToken);
        return true;
    }

    public async Task<bool> TryForfeitSellerListingDepositAsync(
        Wallet? sellerWallet,
        Wallet? buyerWallet,
        Guid auctionId,
        Guid tradeId,
        decimal sellerDeposit,
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        if (buyerWallet == null || !await CanSettleAsync(sellerWallet, auctionId, sellerDeposit, $"SELLER-FORFEIT-{tradeId}", cancellationToken) || sellerWallet == null)
        {
            return false;
        }

        var forfeitJournal = await _ledgerService.PostSellerListingDepositForfeitedWithCompensationAsync(
            sellerWallet.Id,
            buyerWallet.Id,
            sellerDeposit,
            tradeId,
            cancellationToken);

        var compensationAmount = Math.Round(sellerDeposit * _auctionDefaults.SellerCompensationRate, 2);

        var sellerForfeitTx = new AuctionTransaction
        {
            Id = Guid.NewGuid(),
            WalletId = sellerWallet.Id,
            AuctionId = auctionId,
            AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_FORFEITED,
            TransactionStatus = TransactionStatus.COMPLETED,
            Amount = sellerDeposit,
            BalanceBefore = sellerWallet.AvailableBalance,
            BalanceAfter = sellerWallet.AvailableBalance,
            LedgerJournalId = forfeitJournal.Id,
            JournalCode = forfeitJournal.JournalCode,
            CreatedAt = utcNow,
            CompletedAt = utcNow
        };
        await _unitOfWork.AuctionTransactions.AddAsync(sellerForfeitTx, cancellationToken);

        if (compensationAmount > 0)
        {
            var buyerCompTx = new AuctionTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = buyerWallet.Id,
                AuctionId = auctionId,
                AuctionTransactionType = AuctionTransactionType.AUCTION_COMPENSATION,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = compensationAmount,
                BalanceBefore = buyerWallet.AvailableBalance - compensationAmount,
                BalanceAfter = buyerWallet.AvailableBalance,
                LedgerJournalId = forfeitJournal.Id,
                JournalCode = forfeitJournal.JournalCode,
                CreatedAt = utcNow,
                CompletedAt = utcNow
            };
            await _unitOfWork.AuctionTransactions.AddAsync(buyerCompTx, cancellationToken);
        }

        return true;
    }
}
