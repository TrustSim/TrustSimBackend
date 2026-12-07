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
        var user = await _unitOfWork.Users.GetByIdAsync(request.Id, cancellationToken);
        if (user == null) throw new NotFoundException($"Không tìm thấy tài khoản người dùng với ID '{request.Id}'.");

        var now = DateTime.UtcNow;
        user.IsActive = request.IsActive;
        user.IsDeleted = !request.IsActive;
        user.DeletedDate = request.IsActive ? null : now;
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

        if (!request.IsActive && _tokenBlacklistService != null)
        {
            await _tokenBlacklistService.RevokeAllUserTokensAsync(user.Id, TimeSpan.FromDays(7));
        }

        return true;
    }
}
