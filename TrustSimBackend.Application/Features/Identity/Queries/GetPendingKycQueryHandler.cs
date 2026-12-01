using TrustSimBackend.Application.Common.Interfaces;
using MediatR;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Queries;

/// <summary>
/// Handler lấy danh sách hồ sơ KYC chờ duyệt.
/// </summary>
public class GetPendingKycQueryHandler : IRequestHandler<GetPendingKycQuery, PagedResult<IdentityVerificationDto>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICloudStorageService _storage;

    public GetPendingKycQueryHandler(IUnitOfWork unitOfWork, ICloudStorageService storage)
    {
        _unitOfWork = unitOfWork;
        _storage = storage;
    }

    public async Task<PagedResult<IdentityVerificationDto>> Handle(GetPendingKycQuery request, CancellationToken cancellationToken)
    {
        var (items, totalCount) = await _unitOfWork.IdentityVerifications.GetPagedAsync(
            request.Filter,
            cancellationToken);

        var dtos = items.Select(v => new IdentityVerificationDto
        {
            Id = v.Id,
            UserConfirmedAt = v.UserConfirmedAt,
            ReviewExpiresAt = v.ReviewExpiresAt,
            UserProfileId = v.UserProfileId,
            UserAccountId = v.UserProfile?.UserAccountId ?? Guid.Empty,
            UserName = v.UserProfile?.UserAccount?.UserName ?? string.Empty,
            FullName = v.UserProfile?.FullName ?? string.Empty,
            IdentityNumber = v.UserProfile?.IdentityNumber ?? string.Empty,
            FrontIdCardUrl = _storage.GetImageReadUrl(v.FrontIdCardUrl),
            BackIdCardUrl = _storage.GetImageReadUrl(v.BackIdCardUrl),
            FaceSelfieUrl = _storage.GetImageReadUrl(v.FaceSelfieUrl),
            FaceSimilarityScore = v.FaceSimilarityScore,
            VerificationMethod = v.VerificationMethod,
            VerificationStatus = v.VerificationStatus,
            RejectionReason = v.RejectionReason,
            SubmittedAt = v.SubmittedAt,
            VerifiedAt = v.VerifiedAt,
            VerifiedByUserName = v.VerifiedByUser?.UserName
        }).ToList();

        return PagedResult<IdentityVerificationDto>.Create(dtos, totalCount, request.Filter.PageIndex, request.Filter.PageSize);
    }
}
