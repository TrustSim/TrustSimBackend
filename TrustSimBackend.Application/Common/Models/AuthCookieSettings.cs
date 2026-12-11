namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình thuộc tính HttpOnly Cookie cho Access/Refresh Token, hỗ trợ cả mô hình same-site và cross-site HTTPS (vd: FE localhost + API ngrok).
/// </summary>
public class AuthCookieSettings
{
    public const string SectionName = "AuthCookies";

    /// <summary>
    /// Chế độ SameSite: "Auto" (mặc định), "Strict", "Lax", hoặc "None".
    /// Ở chế độ "Auto":
    /// - Nếu request đến qua HTTPS và có Origin cross-site (khác host với API) -> SameSite=None; Secure=true (kèm Partitioned).
    /// - Nếu Production same-site -> SameSite=Strict; Secure=true.
    /// - Còn lại (local HTTP same-site) -> SameSite=Lax.
    /// </summary>
    public string SameSiteMode { get; set; } = "Auto";

    /// <summary>
    /// Có đính kèm thuộc tính CHIPS Partitioned khi SameSite=None + Secure hay không (giúp tương thích tốt hơn khi trình duyệt chặn third-party cookie).
    /// </summary>
    public bool PartitionedWhenCrossSite { get; set; } = true;
}
