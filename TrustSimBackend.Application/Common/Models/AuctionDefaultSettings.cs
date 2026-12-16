namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình các thông số mặc định của quy chế đấu giá và xử lý bùng cọc/chống gian lận.
/// </summary>
public class AuctionDefaultSettings
{
    public const string SectionName = "AuctionDefaults";

    /// <summary>Tỷ lệ trích từ tiền cọc bị tịch thu để bồi thường cho bên bị hại (0.50 = 50%).</summary>
    public decimal SellerCompensationRate { get; set; } = 0.50m;

    /// <summary>Tỷ lệ cọc niêm yết người bán dự phòng trên AuctionRule (0.05 = 5%).</summary>
    public decimal DefaultSellerDepositRate { get; set; } = 0.05m;

    /// <summary>Tỷ lệ ký quỹ lũy tiến mặc định theo giá trúng.</summary>
    public decimal DefaultMarginPercentage { get; set; } = 0.10m;

    /// <summary>Hệ số bội bước giá tối đa cho mỗi lượt đặt giá.</summary>
    public int DefaultMaxStepMultiplier { get; set; } = 10;

    /// <summary>Cửa sổ thời gian cuối phiên để kích hoạt gia hạn chống bắn tỉa (giây).</summary>
    public float DefaultExtensionThresholdSeconds { get; set; } = 120f;

    /// <summary>Số lần gia hạn chống bắn tỉa tối đa mỗi người tham gia.</summary>
    public int DefaultMaxSnipeExtensionsPerParticipant { get; set; } = 3;

    /// <summary>Thời hạn mặc định thanh toán sau phiên (giờ).</summary>
    public int DefaultPaymentGracePeriodHours { get; set; } = 24;

    /// <summary>Thời hạn mặc định ký hợp đồng điện tử sau thanh toán (giờ).</summary>
    public int DefaultSigningGracePeriodHours { get; set; } = 24;

    /// <summary>Số bidder độc lập tối thiểu mới đủ điều kiện trao quyền cho Á quân.</summary>
    public int MinimumUniqueBiddersForRunnerUp { get; set; } = 2;

    /// <summary>Tỷ lệ giá Top1/Top2 tối đa cho phép nhằm phát hiện lá chắn giá.</summary>
    public decimal MaxPriceGapRatioForRunnerUp { get; set; } = 1.50m;
}
