namespace TrustSimBackend.Application.Features.Financial.DTOs.Requests;

/// <summary>
/// DTO gửi lên từ Admin khi khóa toàn phần (LOCKED) hoặc mở khóa ví người dùng.
/// </summary>
public class AdminLockWalletRequest
{
    /// <summary>true: Khóa toàn phần ví (LOCKED), false: Mở khóa ví.</summary>
    public bool Lock { get; set; } = true;

    /// <summary>Lý do thực hiện khóa hoặc mở khóa ví.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Nếu true (khi Lock = true), đồng thời vô hiệu hóa tài khoản đăng nhập và thu hồi phiên.</summary>
    public bool AlsoLockUserAccount { get; set; } = false;

    /// <summary>Nếu true (khi Lock = false), đồng thời mở lại tài khoản đăng nhập (IsActive = true) nếu tài khoản chưa bị xóa mềm.</summary>
    public bool AlsoUnlockUserAccount { get; set; } = true;
}
