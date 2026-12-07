using System.Text.Json;
using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Features.Identity.Constants;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Commands;

/// <summary>Seal the applicant's assertions. No verified identity is changed here.</summary>
public class ConfirmEkycCommandHandler(IUnitOfWork unitOfWork) : IRequestHandler<ConfirmEkycCommand, UserProfileDto>
{
    public async Task<UserProfileDto> Handle(ConfirmEkycCommand request, CancellationToken cancellationToken)
    {
        var user = await unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản.");
        var profile = user.UserProfile ?? throw new NotFoundException("Không tìm thấy hồ sơ.");
        var verification = await unitOfWork.IdentityVerifications.GetByIdAsync(request.VerificationId, cancellationToken);
        if (verification == null || verification.UserProfileId != profile.Id)
            throw new NotFoundException("Không tìm thấy hồ sơ xác minh.");
        if (!request.Accepted || request.ReviewedData == null)
            throw new BadRequestException("Vui lòng xem lại thông tin và xác nhận trước khi gửi.");
        var reviewed = request.ReviewedData.NormalizeAndValidate();
        if (verification.UserConfirmedAt.HasValue)
        {
            if (EkycReviewedData.Read(verification.ReviewedDataJson) != reviewed)
                throw new BadRequestException("Hồ sơ đã gửi không thể chỉnh sửa. Vui lòng tạo hồ sơ mới.");
            // Safe retry after a lost response; never reapply or reopen the submission.
            return ToDto();
        }
        if (profile.VerificationStatus == VerificationStatus.VERIFIED)
            throw new IdentityAlreadyVerifiedException();
        if (verification.VerificationStatus != VerificationStatus.PENDING_VERIFICATION)
            throw new BadRequestException("Hồ sơ không còn được phép xác nhận.");
        if (!verification.ReviewExpiresAt.HasValue || verification.ReviewExpiresAt <= DateTime.UtcNow)
            throw new BadRequestException("Phiên xem lại đã hết hạn. Vui lòng chụp và phân tích lại giấy tờ.");
        if (request.ExpectedVersion == Guid.Empty || request.ExpectedVersion != verification.ReviewVersion)
            throw new BadRequestException("Hồ sơ đã thay đổi. Vui lòng tải lại trước khi gửi.");
        var latest = await unitOfWork.IdentityVerifications.GetLatestByUserIdAsync(user.Id, cancellationToken);
        if (latest?.Id != verification.Id)
            throw new BadRequestException("Đã có hồ sơ mới hơn. Vui lòng xác nhận hồ sơ mới nhất.");
        if (await unitOfWork.Users.ExistsByIdentityNumberAsync(reviewed.IdentityNumber, user.Id, cancellationToken))
        {
            var rejectedAt = DateTime.UtcNow;
            verification.VerificationStatus = VerificationStatus.REJECTED;
            verification.VerificationMethod = "AUTOMATED_DUPLICATE_IDENTITY_CHECK";
            verification.RejectionReason = IdentityRejectionMessages.DuplicateIdentitySubmitted;
            verification.VerifiedAt = rejectedAt;
            verification.ReviewVersion = Guid.NewGuid();
            verification.UpdatedDate = rejectedAt;

            profile.VerificationStatus = VerificationStatus.REJECTED;
            profile.KycVersion = Guid.NewGuid();
            profile.UpdatedDate = rejectedAt;

            unitOfWork.Users.Update(user);
            unitOfWork.IdentityVerifications.Update(verification);
            await unitOfWork.SaveChangesAsync(cancellationToken);

            throw new BadRequestException(IdentityRejectionMessages.DuplicateIdentitySubmitted);
        }
        verification.ReviewedDataJson = JsonSerializer.Serialize(reviewed);
        verification.UserConfirmedAt = DateTime.UtcNow;
        verification.ReviewVersion = Guid.NewGuid();
        verification.VerificationMethod = "MANUAL_ADMIN_REVIEW";
        verification.UpdatedDate = DateTime.UtcNow;
        // Face comparison is not proof of liveness or document authenticity.
        profile.VerificationStatus = VerificationStatus.PENDING_VERIFICATION;
        profile.KycVersion = Guid.NewGuid();
        profile.UpdatedDate = DateTime.UtcNow;
        unitOfWork.Users.Update(user);
        unitOfWork.IdentityVerifications.Update(verification);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return ToDto();

        UserProfileDto ToDto() => new()
        {
            UserId = user.Id, UserName = user.UserName ?? "", Email = user.Email ?? "",
            FullName = profile.FullName, PhoneNumber = profile.PhoneNumber, Address = profile.Address,
            AvatarImg = profile.AvatarImg, IdentityNumber = profile.IdentityNumber, DateOfBirth = profile.DateOfBirth,
            VerificationStatus = profile.VerificationStatus, Role = user.Role.ToString(), IsActive = user.IsActive,
            WalletBalance = user.Wallet?.AvailableBalance ?? 0
        };
    }
}
