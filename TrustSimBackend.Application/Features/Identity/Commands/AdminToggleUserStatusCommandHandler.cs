using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Commands;

public class AdminToggleUserStatusCommandHandler : IRequestHandler<AdminToggleUserStatusCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITokenBlacklistService? _tokenBlacklistService;

    public AdminToggleUserStatusCommandHandler(
        IUnitOfWork unitOfWork,
        ITokenBlacklistService? tokenBlacklistService = null)
    {
        _unitOfWork = unitOfWork;
        _tokenBlacklistService = tokenBlacklistService;
    }

    public async Task<bool> Handle(AdminToggleUserStatusCommand request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdIncludingDeletedAsync(request.Id, cancellationToken)
            ?? await _unitOfWork.Users.GetByIdAsync(request.Id, cancellationToken);
        if (user == null) throw new NotFoundException($"Không tìm thấy tài khoản người dùng với ID '{request.Id}'.");

        var now = DateTime.UtcNow;
        user.IsActive = request.IsActive;
        if (request.IsActive && user.IsDeleted)
        {
            // Khôi phục tương thích ngược cho tài khoản cũ từng bị gán nhầm IsDeleted = true khi khóa
            user.IsDeleted = false;
            user.DeletedDate = null;
        }
        user.UpdatedDate = now;

        if (!request.IsActive)
        {
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            if (_unitOfWork.RefreshTokens != null)
            {
                await _unitOfWork.RefreshTokens.RevokeAllUserTokensAsync(
                    user.Id,
                    "Tài khoản bị quản trị viên khóa.",
                    cancellationToken: cancellationToken);
            }
        }

        _unitOfWork.Users.Update(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (_tokenBlacklistService != null)
        {
            if (!request.IsActive)
            {
                await _tokenBlacklistService.RevokeAllUserTokensAsync(user.Id, TimeSpan.FromDays(7));
            }
            else
            {
                await _tokenBlacklistService.ClearUserRevocationAsync(user.Id);
            }
        }

        return true;
    }
}
