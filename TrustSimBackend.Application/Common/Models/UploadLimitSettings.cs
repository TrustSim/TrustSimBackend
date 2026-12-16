namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình giới hạn dung lượng tệp tải lên cho eKYC, Avatar, Import danh mục và Chat.
/// </summary>
public class UploadLimitSettings
{
    public const string SectionName = "UploadLimits";

    public long EkycMaxFileBytes { get; set; } = 5 * 1024 * 1024;
    public long AvatarMaxFileBytes { get; set; } = 5 * 1024 * 1024;
    public long CatalogImportMaxFileBytes { get; set; } = 20 * 1024 * 1024;
    public long ChatAttachmentMaxFileBytes { get; set; } = 25 * 1024 * 1024;
}
