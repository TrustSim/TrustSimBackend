namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình phát hành và xác thực JSON Web Token (JWT).
/// </summary>
public class JwtSettings
{
    public const string SectionName = "JwtSettings";

    public string SecretKey { get; set; } = string.Empty;
    public string Issuer { get; set; } = "TrustSimBackend";
    public string Audience { get; set; } = "TrustSimClient";
    public int AccessTokenExpiryMinutes { get; set; } = 15;
    public int RefreshTokenExpiryDays { get; set; } = 7;
}
