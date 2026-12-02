namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Kiểm tra điều kiện bắt buộc (Mã PIN + Chữ ký số đang kích hoạt) trước khi tham gia hoặc tổ chức đấu giá SIM.
/// </summary>
public interface IUserSigningEligibilityService
{
    Task EnsureCanParticipateInAuctionAsync(Guid userId, CancellationToken cancellationToken = default);
}
