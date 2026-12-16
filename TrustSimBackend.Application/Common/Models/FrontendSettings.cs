namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình URL gốc của ứng dụng Frontend để tạo liên kết điều hướng.
/// </summary>
public class FrontendSettings
{
    public const string SectionName = "Frontend";

    public string BaseUrl { get; set; } = string.Empty;
}
