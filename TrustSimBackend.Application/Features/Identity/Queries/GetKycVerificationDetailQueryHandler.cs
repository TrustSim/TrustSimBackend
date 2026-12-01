using TrustSimBackend.Application.Common.Interfaces;
using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Queries;

/// <summary>
/// Handler lấy chi tiết hồ sơ xác minh KYC (bằng chứng ảnh, kết quả OCR, điểm AWS CompareFaces) cho Admin.
/// </summary>
public class GetKycVerificationDetailQueryHandler : IRequestHandler<GetKycVerificationDetailQuery, IdentityVerificationDetailDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICloudStorageService _storage;

    public GetKycVerificationDetailQueryHandler(IUnitOfWork unitOfWork, ICloudStorageService storage)
    {
        _unitOfWork = unitOfWork;
        _storage = storage;
    }

    public async Task<IdentityVerificationDetailDto> Handle(GetKycVerificationDetailQuery request, CancellationToken cancellationToken)
    {
        var v = await _unitOfWork.IdentityVerifications.GetDetailByIdAsync(request.VerificationId, cancellationToken);
        if (v == null)
        {
            throw new NotFoundException($"Không tìm thấy hồ sơ xác minh KYC với ID '{request.VerificationId}'.");
        }

        return new IdentityVerificationDetailDto
        {
            Id = v.Id,
            ReviewVersion = v.ReviewVersion,
            UserProfileId = v.UserProfileId,
            UserAccountId = v.UserProfile?.UserAccountId ?? Guid.Empty,
            UserName = v.UserProfile?.UserAccount?.UserName ?? string.Empty,
            UserEmail = v.UserProfile?.UserAccount?.UserEmail ?? string.Empty,
            FullName = v.UserProfile?.FullName ?? string.Empty,
            IdentityNumber = v.UserProfile?.IdentityNumber ?? string.Empty,
            DateOfBirth = v.UserProfile?.DateOfBirth,
            Address = v.UserProfile?.Address ?? string.Empty,
            PhoneNumber = v.UserProfile?.PhoneNumber ?? string.Empty,
            FrontIdCardUrl = _storage.GetImageReadUrl(v.FrontIdCardUrl),
            BackIdCardUrl = _storage.GetImageReadUrl(v.BackIdCardUrl),
            FaceSelfieUrl = _storage.GetImageReadUrl(v.FaceSelfieUrl),
            FaceSimilarityScore = v.FaceSimilarityScore,
            OcrRawData = v.OcrRawData,
            ReviewedData = EkycReviewedData.Read(v.ReviewedDataJson),
            UserConfirmedAt = v.UserConfirmedAt,
            VerificationMethod = v.VerificationMethod,
            VerificationStatus = v.VerificationStatus,
            RejectionReason = v.RejectionReason,
            SubmittedAt = v.SubmittedAt,
            VerifiedAt = v.VerifiedAt,
            VerifiedByUserId = v.VerifiedByUserId,
            VerifiedByUserName = v.VerifiedByUser?.UserName
        };
    }
}
