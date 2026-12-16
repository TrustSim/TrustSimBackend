using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Financial.Commands;

public class AdminFreezeWalletCommandHandler : IRequestHandler<AdminFreezeWalletCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;

    public AdminFreezeWalletCommandHandler(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<bool> Handle(AdminFreezeWalletCommand request, CancellationToken cancellationToken)
    {
        var wallet = await _unitOfWork.Wallets.GetByIdAsync(request.WalletId, cancellationToken);
        if (wallet == null) throw new NotFoundException($"Không tìm thấy ví tiền với ID '{request.WalletId}'.");

        if (wallet.WalletStatus == WalletStatus.LOCKED)
        {
            throw new BadRequestException("Ví đang ở trạng thái khóa toàn phần (LOCKED). Vui lòng sử dụng chức năng Mở khóa ví sau khi kiểm toán.");
        }

        var now = DateTime.UtcNow;
        if (request.Freeze)
        {
            wallet.FreezeByAdmin(utcNow: now);
        }
        else
        {
            if (wallet.WalletStatus == WalletStatus.FROZEN && !wallet.IsAdminFrozen)
            {
                throw new BadRequestException("Ví này hiện chỉ đang đóng băng tạm thời theo phiên đấu giá/chờ thanh toán, không ở trạng thái đóng băng thủ công ([ADMIN_FREEZE]).");
            }

            var hasActiveObligation = await _unitOfWork.Wallets.HasActiveAuctionOrTradeObligationAsync(wallet.UserAccountId, cancellationToken);
            wallet.UnfreezeByAdmin(hasActiveObligation, now);
        }

        _unitOfWork.Wallets.Update(wallet);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}
