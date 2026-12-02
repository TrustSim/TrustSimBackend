using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Commands;

/// <summary>
/// Xử lý cập nhật thông tin cá nhân của người dùng.
/// </summary>
public class UpdateProfileCommandHandler : IRequestHandler<UpdateProfileCommand, UserProfileDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IUserPinService? _userPinService;

    public UpdateProfileCommandHandler(IUnitOfWork unitOfWork, IUserPinService? userPinService = null)
    {
        _unitOfWork = unitOfWork;
        _userPinService = userPinService;
    }

    public async Task<UserProfileDto> Handle(UpdateProfileCommand request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken);
        if (user == null)
        {
            throw new NotFoundException(nameof(UserAccount), request.UserId);
        }

        if (_userPinService != null && !string.IsNullOrWhiteSpace(user.TransactionPinHash))
        {
            await _userPinService.VerifyAndEnforcePinAsync(user, request.Pin, cancellationToken);
        }

        var normalizedPhone = request.PhoneNumber.Trim();
        var normalizedIdentity = request.IdentityNumber.Trim();
        if (user.UserProfile is { } existing)
        {
            var latest = await _unitOfWork.IdentityVerifications.GetLatestByUserIdAsync(user.Id, cancellationToken);
            var protectedIdentity = existing.VerificationStatus == Domain.Enums.VerificationStatus.VERIFIED
                || (latest?.UserConfirmedAt != null && latest.VerificationStatus == Domain.Enums.VerificationStatus.PENDING_VERIFICATION);
            if (protectedIdentity && (request.FullName.Trim() != existing.FullName || normalizedIdentity != existing.IdentityNumber
                || request.Address.Trim() != existing.Address
                || (request.DateOfBirth.HasValue && request.DateOfBirth.Value.Date != existing.DateOfBirth?.Date)))
                throw new BadRequestException("Thông tin định danh đã xác minh hoặc đang đối soát chỉ được thay đổi qua quy trình eKYC.");
        }

        // 1. Kiểm tra SĐT có bị trùng với tài khoản khác không
        if (await _unitOfWork.Users.ExistsByPhoneNumberAsync(normalizedPhone, request.UserId, cancellationToken))
        {
            throw new BadRequestException($"Số điện thoại '{normalizedPhone}' đã được sử dụng bởi người dùng khác.");
        }

        // 2. Kiểm tra CCCD có bị trùng với tài khoản khác không
        if (await _unitOfWork.Users.ExistsByIdentityNumberAsync(normalizedIdentity, request.UserId, cancellationToken))
        {
            throw new BadRequestException($"Số CCCD/CMND '{normalizedIdentity}' đã được sử dụng bởi người dùng khác.");
        }

        // 3. Khởi tạo Profile nếu chưa có
        if (user.UserProfile == null)
        {
            user.UserProfile = new UserProfile
            {
                Id = Guid.NewGuid(),
                UserAccountId = user.Id,
                Email = user.UserEmail
            };
        }

        // 4. Cập nhật thông tin
        user.UserProfile.FullName = request.FullName.Trim();
        user.UserProfile.PhoneNumber = normalizedPhone;
        user.UserProfile.IdentityNumber = normalizedIdentity;
        user.UserProfile.Address = request.Address.Trim();
        if (request.DateOfBirth.HasValue)
        {
            user.UserProfile.DateOfBirth = DateTime.SpecifyKind(request.DateOfBirth.Value, DateTimeKind.Utc);
        }

        _unitOfWork.Users.Update(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // 5. Trả về DTO sau khi cập nhật
        return new UserProfileDto
        {
            UserId = user.Id,
            UserName = user.UserName ?? string.Empty,
            Email = user.Email ?? string.Empty,
            FullName = user.UserProfile.FullName,
            PhoneNumber = user.UserProfile.PhoneNumber,
            Address = user.UserProfile.Address,
            AvatarImg = user.UserProfile.AvatarImg,
            IdentityNumber = user.UserProfile.IdentityNumber,
            DateOfBirth = user.UserProfile.DateOfBirth,
            VerificationStatus = user.UserProfile.VerificationStatus,
            Role = user.Role.ToString(),
            IsActive = user.IsActive,
            WalletBalance = user.Wallet?.AvailableBalance ?? 0
        };
    }
}
