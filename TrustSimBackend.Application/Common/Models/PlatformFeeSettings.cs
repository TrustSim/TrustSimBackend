namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình tỷ lệ phí hoa hồng sàn trên các giao dịch chuyển nhượng và khiếu nại.
/// </summary>
public class PlatformFeeSettings
{
    public const string SectionName = "PlatformFees";

    /// <summary>Tỷ lệ phí sàn mặc định (VD: 0.05 = 5%).</summary>
    public decimal DefaultFeePercent { get; set; } = 0.05m;
}
