using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Features.Identity.Constants;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Commands;

/// <summary>Approve a sealed applicant snapshot after evidence review. Never issue signing credentials.</summary>
public class ReviewKycCommandHandler(IUnitOfWork unitOfWork) : IRequestHandler<ReviewKycCommand, bool>
{
    public async Task<bool> Handle(ReviewKycCommand request, CancellationToken cancellationToken)
    {
        var verification = await unitOfWork.IdentityVerifications.GetByIdAsync(request.VerificationId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hồ sơ xác minh.");
        if (request.Status != VerificationStatus.VERIFIED && request.Status != VerificationStatus.REJECTED)
            throw new BadRequestException("Chỉ được phê duyệt hoặc từ chối hồ sơ.");
        if (verification.VerificationStatus != VerificationStatus.PENDING_VERIFICATION)
            throw new BadRequestException("Hồ sơ đã được xử lý.");
        if (!verification.UserConfirmedAt.HasValue || verification.ReviewedDataJson == null)
            throw new BadRequestException("Hồ sơ chưa có bước xác nhận. Vui lòng yêu cầu người dùng nộp lại.");
        if (request.ExpectedVersion == Guid.Empty || request.ExpectedVersion != verification.ReviewVersion)
            throw new BadRequestException("Hồ sơ đã thay đổi. Vui lòng tải lại trước khi duyệt.");
        if (request.Status == VerificationStatus.VERIFIED && !request.EvidenceChecked)
            throw new BadRequestException("Cần đối chiếu giấy tờ và chân dung trước khi phê duyệt.");
        if (request.Status == VerificationStatus.REJECTED && (string.IsNullOrWhiteSpace(request.RejectionReason) || request.RejectionReason.Trim().Length > 500))
            throw new BadRequestException("Vui lòng nhập lý do từ chối, tối đa 500 ký tự.");
        var profile = verification.UserProfile ?? throw new BadRequestException("Không tìm thấy hồ sơ người dùng.");
        if (request.AdminUserId == Guid.Empty || profile.UserAccountId == request.AdminUserId)
            throw new ForbiddenAccessException("Quản trị viên không được tự phê duyệt hoặc từ chối hồ sơ eKYC của chính mình.");
        if (profile.VerificationStatus == VerificationStatus.VERIFIED)
            throw new IdentityAlreadyVerifiedException();
        var latest = await unitOfWork.IdentityVerifications.GetLatestByUserIdAsync(profile.UserAccountId, cancellationToken);
        if (latest?.Id != verification.Id)
            throw new BadRequestException("Đã có hồ sơ mới hơn. Không được duyệt hồ sơ cũ.");
        var reviewed = EkycReviewedData.Read(verification.ReviewedDataJson)?.NormalizeAndValidate()
            ?? throw new BadRequestException("Hồ sơ thiếu thông tin đã xác nhận.");
        if (request.Status == VerificationStatus.VERIFIED)
        {
            if (await unitOfWork.Users.ExistsByIdentityNumberAsync(reviewed.IdentityNumber, profile.UserAccountId, cancellationToken))
                throw new BadRequestException(IdentityRejectionMessages.DuplicateIdentityAdminApprovalBlocked);
            reviewed.ApplyTo(profile);
        }
        var now = DateTime.UtcNow;
        profile.VerificationStatus = request.Status;
        profile.KycVersion = Guid.NewGuid();
        profile.UpdatedDate = now;
        verification.ReviewVersion = Guid.NewGuid();
        verification.VerificationStatus = request.Status;
        verification.RejectionReason = request.Status == VerificationStatus.REJECTED ? request.RejectionReason!.Trim() : null;
        verification.VerifiedAt = now;
        verification.VerifiedByUserId = request.AdminUserId;
        verification.VerificationMethod = "MANUAL_ADMIN_REVIEW";
        verification.UpdatedDate = now;
        unitOfWork.IdentityVerifications.Update(verification);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}
