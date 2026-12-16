using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Financial.Commands;

public class AdminAdjustBalanceCommandHandler : IRequestHandler<AdminAdjustBalanceCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILedgerService _ledgerService;
    private readonly IRedisAuctionCacheService? _redisCache;

    public AdminAdjustBalanceCommandHandler(
        IUnitOfWork unitOfWork,
        ILedgerService ledgerService,
        IRedisAuctionCacheService? redisCache = null)
    {
        _unitOfWork = unitOfWork;
        _ledgerService = ledgerService;
        _redisCache = redisCache;
    }

    public async Task<bool> Handle(AdminAdjustBalanceCommand request, CancellationToken cancellationToken)
    {
        if (request.Amount == 0)
        {
            throw new BadRequestException("Số tiền điều chỉnh phải khác 0 VNĐ.");
        }

        var wallet = await _unitOfWork.Wallets.GetByIdAsync(request.WalletId, cancellationToken);
        if (wallet == null) throw new NotFoundException($"Không tìm thấy ví tiền với ID '{request.WalletId}'.");

        var beforeBalance = wallet.AvailableBalance;
        var newBalance = beforeBalance + request.Amount;
        if (newBalance < 0) throw new BadRequestException("Số dư khả dụng sau điều chỉnh không được nhỏ hơn 0.");

        var now = DateTime.UtcNow;
        var txCode = $"ADJ-{now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6].ToUpper()}";
        var tx = new WalletTransaction
        {
            Id = Guid.NewGuid(),
            WalletId = wallet.Id,
            TransactionCode = txCode,
            WalletTransactionType = request.Amount >= 0 ? WalletTransactionType.TOP_UP : WalletTransactionType.WITHDRAW,
            Amount = Math.Abs(request.Amount),
            BalanceBefore = beforeBalance,
            BalanceAfter = newBalance,
            TransactionStatus = TransactionStatus.COMPLETED,
            Description = $"[Admin Adjustment] {request.Reason}",
            CreatedDate = now,
            CreatedBy = request.AdminId != Guid.Empty ? request.AdminId.ToString() : "ADMIN"
        };

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await _unitOfWork.WalletTransactions.AddAsync(tx, cancellationToken);
            // PostAdminAdjustmentAsync tự động ghi Journal/EntryHash/ECDsa và cập nhật Materialized Balance của Wallet.
            await _ledgerService.PostAdminAdjustmentAsync(
                wallet.Id,
                request.Amount,
                txCode,
                request.Reason,
                referenceId: tx.Id,
                idempotencyKey: $"ADJ-{txCode}",
                cancellationToken: cancellationToken);

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);

            if (_redisCache != null)
            {
                await _redisCache.SyncWalletBalanceAsync(wallet.UserAccountId, wallet.AvailableBalance, wallet.LockedBalance, cancellationToken);
            }

            return true;
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }
    }
}
