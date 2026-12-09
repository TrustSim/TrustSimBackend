using MediatR;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;

namespace TrustSimBackend.Application.Features.Identity.DTOs.Requests;

/// <summary>
/// Xác nhận thông tin do người dùng đối chiếu và kiểm tra điều kiện duyệt dựa trên kết quả eKYC đã lưu.
/// </summary>
public record ConfirmEkycCommand(
    Guid VerificationId,
    Guid UserId = default,
    EkycReviewedData? ReviewedData = null,
    Guid ExpectedVersion = default,
    bool Accepted = false
) : IRequest<UserProfileDto>;
