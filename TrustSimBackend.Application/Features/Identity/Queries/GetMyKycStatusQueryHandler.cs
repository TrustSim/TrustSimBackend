using TrustSimBackend.Application.Common.Interfaces;
using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Queries;

/// <summary>
/// Handler lấy trạng thái KYC gần nhất của người dùng hiện tại.
/// </summary>
public class GetMyKycStatusQueryHandler : IRequestHandler<GetMyKycStatusQuery, IdentityVerificationDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICloudStorageService _storage;

    public GetMyKycStatusQueryHandler(IUnitOfWork unitOfWork, ICloudStorageService storage)
    {
        _unitOfWork = unitOfWork;
        _storage = storage;
    }

    public async Task<IdentityVerificationDto> Handle(GetMyKycStatusQuery request, CancellationToken cancellationToken)
    {
        var verification = await _unitOfWork.IdentityVerifications.GetLatestByUserIdAsync(request.UserId, cancellationToken);
        if (verification == null)
        {
            throw new NotFoundException("Bạn chưa nộp hồ sơ xác minh KYC nào.");
        }

        return new IdentityVerificationDto
        {
            Id = verification.Id,
            UserConfirmedAt = verification.UserConfirmedAt,
            ReviewedData = EkycReviewedData.Read(verification.ReviewedDataJson),
            ReviewExpiresAt = verification.ReviewExpiresAt,
            UserProfileId = verification.UserProfileId,
            UserAccountId = verification.UserProfile?.UserAccountId ?? Guid.Empty,
            UserName = verification.UserProfile?.UserAccount?.UserName ?? string.Empty,
            FullName = verification.UserProfile?.FullName ?? string.Empty,
            IdentityNumber = verification.UserProfile?.IdentityNumber ?? string.Empty,
            FrontIdCardUrl = _storage.GetImageReadUrl(verification.FrontIdCardUrl),
            BackIdCardUrl = _storage.GetImageReadUrl(verification.BackIdCardUrl),
            FaceSelfieUrl = _storage.GetImageReadUrl(verification.FaceSelfieUrl),
            FaceSimilarityScore = verification.FaceSimilarityScore,
            VerificationMethod = verification.VerificationMethod,
            VerificationStatus = verification.VerificationStatus,
            RejectionReason = verification.RejectionReason,
            SubmittedAt = verification.SubmittedAt,
            VerifiedAt = verification.VerifiedAt,
            VerifiedByUserName = verification.VerifiedByUser?.UserName
        };
    }
}
