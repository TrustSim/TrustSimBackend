namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình danh sách Origin được phép CORS khi truyền Credentials/Cookie.
/// </summary>
public class CorsSettings
{
    public const string SectionName = "Cors";

    public List<string> AllowedOrigins { get; set; } = new();
}
