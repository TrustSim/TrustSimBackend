namespace TrustSimBackend.Application.Features.Identity.Constants;

/// <summary>
/// Chuẩn hóa thông báo từ chối rõ ràng cho quy trình xác thực danh tính eKYC.
/// </summary>
public static class IdentityRejectionMessages
{
    public const string DuplicateIdentitySubmitted =
        "Xác thực danh tính (eKYC) bị từ chối: Số CMND/CCCD này đã được đăng ký và xác thực cho một tài khoản khác trên hệ thống.";

    public const string DuplicateIdentityAdminApprovalBlocked =
        "Không thể phê duyệt: Số CMND/CCCD của hồ sơ này đã được xác thực cho một tài khoản khác trên hệ thống. Vui lòng từ chối hồ sơ với lý do trùng CCCD.";
}
