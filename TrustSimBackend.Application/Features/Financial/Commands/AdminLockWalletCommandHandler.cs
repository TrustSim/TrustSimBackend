using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Financial.Commands;

/// <summary>
/// Handler xử lý lệnh Admin khóa toàn phần (LOCKED) hoặc mở khóa ví người dùng có kiểm tra đối soát số dư và bảo toàn khóa đấu giá.
/// </summary>
public class AdminLockWalletCommandHandler : IRequestHandler<AdminLockWalletCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITokenBlacklistService? _tokenBlacklistService;

    public AdminLockWalletCommandHandler(
        IUnitOfWork unitOfWork,
        ITokenBlacklistService? tokenBlacklistService = null)
    {
        _unitOfWork = unitOfWork;
        _tokenBlacklistService = tokenBlacklistService;
    }

    public async Task<bool> Handle(AdminLockWalletCommand request, CancellationToken cancellationToken)
    {
        var wallet = await _unitOfWork.Wallets.GetByIdAsync(request.WalletId, cancellationToken);
        if (wallet == null)
        {
            throw new NotFoundException($"Không tìm thấy ví tiền với ID '{request.WalletId}'.");
        }

        var now = DateTime.UtcNow;

        if (request.Lock)
        {
            var actor = request.AdminId != Guid.Empty ? request.AdminId.ToString() : "ADMIN";
            wallet.Lock(request.Reason.Trim(), actor, now);
            _unitOfWork.Wallets.Update(wallet);

            Guid? disabledUserId = null;
            if (request.AlsoLockUserAccount)
            {
                var user = await _unitOfWork.Users.GetByIdAsync(wallet.UserAccountId, cancellationToken);
                if (user != null)
                {
                    user.IsActive = false;
                    user.SecurityStamp = Guid.NewGuid().ToString("N");
                    user.UpdatedDate = now;
                    user.UpdatedBy = actor;
                    await _unitOfWork.RefreshTokens.RevokeAllUserTokensAsync(
                        user.Id,
                        $"Ví và tài khoản bị khóa toàn phần bởi quản trị viên: {request.Reason.Trim()}",
                        cancellationToken: cancellationToken);
                    _unitOfWork.Users.Update(user);
                    disabledUserId = user.Id;
                }
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            if (disabledUserId.HasValue && _tokenBlacklistService != null)
            {
                await _tokenBlacklistService.RevokeAllUserTokensAsync(disabledUserId.Value, TimeSpan.FromDays(7));
            }

            return true;
        }

        // Mở khóa từ LOCKED: chỉ cho phép khi số dư ví khớp 100% với Sổ cái kép
        if (wallet.WalletStatus != WalletStatus.LOCKED)
        {
            throw new BadRequestException("Ví hiện không ở trạng thái khóa toàn phần (LOCKED).");
        }

        var (calculatedAvailable, calculatedLocked) = await _unitOfWork.LedgerEntries.GetCalculatedWalletBalanceAsync(wallet.Id, cancellationToken);
        if (wallet.AvailableBalance != calculatedAvailable || wallet.LockedBalance != calculatedLocked)
        {
            throw new BadRequestException(
                $"Không thể mở khóa ví vì số dư ví (Available: {wallet.AvailableBalance:N0} ₫, Locked: {wallet.LockedBalance:N0} ₫) đang lệch so với Sổ cái kép (Available: {calculatedAvailable:N0} ₫, Locked: {calculatedLocked:N0} ₫). Vui lòng kiểm tra và phục hồi số dư trước.");
        }

        var actorUnlock = request.AdminId != Guid.Empty ? request.AdminId.ToString() : "ADMIN";
        var hasActiveObligation = await _unitOfWork.Wallets.HasActiveAuctionOrTradeObligationAsync(wallet.UserAccountId, cancellationToken: cancellationToken);
        wallet.Unlock(hasActiveObligation, now);
        _unitOfWork.Wallets.Update(wallet);

        Guid? unlockedUserId = null;
        if (request.AlsoUnlockUserAccount)
        {
            var user = await _unitOfWork.Users.GetByIdIncludingDeletedAsync(wallet.UserAccountId, cancellationToken)
                ?? await _unitOfWork.Users.GetByIdAsync(wallet.UserAccountId, cancellationToken);
            if (user != null && !user.IsDeleted && !user.IsActive)
            {
                user.IsActive = true;
                user.UpdatedDate = now;
                user.UpdatedBy = actorUnlock;
                _unitOfWork.Users.Update(user);
                unlockedUserId = user.Id;
            }
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (unlockedUserId.HasValue && _tokenBlacklistService != null)
        {
            await _tokenBlacklistService.ClearUserRevocationAsync(unlockedUserId.Value);
        }

        return true;
    }
}
