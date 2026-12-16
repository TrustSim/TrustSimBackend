namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình khởi tạo dữ liệu mẫu trong môi trường Demo.
/// </summary>
public class DemoSettings
{
    public const string SectionName = "Demo";

    public bool AutoSeed { get; set; }
    public string LegacyAccountsDatabase { get; set; } = string.Empty;
}
