using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Queries;

public class AdminGetUserByIdQueryHandler : IRequestHandler<AdminGetUserByIdQuery, AdminUserDetailDto>
{
    private readonly IUnitOfWork _unitOfWork;

    public AdminGetUserByIdQueryHandler(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<AdminUserDetailDto> Handle(AdminGetUserByIdQuery request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.Id, cancellationToken);
        if (user == null) throw new NotFoundException($"Không tìm thấy người dùng với ID '{request.Id}'.");

        return new AdminUserDetailDto
        {
            Id = user.Id,
            UserName = user.UserName ?? string.Empty,
            Email = user.Email ?? string.Empty,
            Role = user.Role,
            IsActive = user.IsActive && !user.IsDeleted,
            FullName = user.UserProfile?.FullName ?? string.Empty,
            PhoneNumber = user.UserProfile?.PhoneNumber ?? string.Empty,
            Address = user.UserProfile?.Address ?? string.Empty,
            IdentityNumber = user.UserProfile?.IdentityNumber ?? string.Empty,
            DateOfBirth = user.UserProfile?.DateOfBirth,
            AvatarImg = user.UserProfile?.AvatarImg ?? string.Empty,
            VerificationStatus = user.UserProfile?.VerificationStatus ?? VerificationStatus.PENDING_VERIFICATION,
            AvailableBalance = user.Wallet?.AvailableBalance ?? 0m,
            LockedBalance = user.Wallet?.LockedBalance ?? 0m,
            HasPkiKeys = user.UserSecurityProfile != null,
            CreatedDate = user.CreatedDate
        };
    }
}
