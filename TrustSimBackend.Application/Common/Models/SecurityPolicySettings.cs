namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình chính sách mật khẩu, khóa đăng nhập, mã PIN ký số và mật mã PKI/HSM.
/// </summary>
public class SecurityPolicySettings
{
    public const string SectionName = "SecurityPolicies";

    public int PasswordRequiredLength { get; set; } = 8;
    public bool PasswordRequireDigit { get; set; } = true;
    public bool PasswordRequireLowercase { get; set; } = true;
    public bool PasswordRequireUppercase { get; set; } = true;
    public bool PasswordRequireNonAlphanumeric { get; set; } = true;

    public int MaxFailedLoginAttempts { get; set; } = 5;
    public int DefaultLockoutMinutes { get; set; } = 15;

    public int UserPinMaxFailedAttempts { get; set; } = 5;
    public int UserPinLockMinutes { get; set; } = 10;
    public int UserPinHashingIterations { get; set; } = 100_000;

    /// <summary>Khóa AES-256 bảo vệ khóa riêng PKI nội bộ khi không truyền passphrase riêng.</summary>
    public string PkiEncryptionSecret { get; set; } = string.Empty;

    /// <summary>Thời gian cache PEM Public Key của SoftHSM trong MemoryCache (phút).</summary>
    public int HsmPublicKeyCacheMinutes { get; set; } = 60;

    /// <summary>Thời hạn hiệu lực mã OTP ký hợp đồng qua Email (phút).</summary>
    public int ContractOtpExpiryMinutes { get; set; } = 5;
}
