namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình hạn mức nạp tiền, rút tiền và ngưỡng trần giao dịch ví/Escrow.
/// </summary>
public class WalletLimitSettings
{
    public const string SectionName = "WalletLimits";

    /// <summary>Số tiền nạp tối thiểu mỗi lần (VNĐ).</summary>
    public decimal MinDepositAmount { get; set; } = 10_000m;

    /// <summary>Số tiền nạp tối đa mỗi lần (VNĐ).</summary>
    public decimal MaxDepositAmount { get; set; } = 500_000_000m;

    /// <summary>Số tiền user rút tối thiểu mỗi lệnh (VNĐ).</summary>
    public decimal MinWithdrawAmount { get; set; } = 50_000m;

    /// <summary>Số tiền user rút tối đa mỗi lệnh (VNĐ).</summary>
    public decimal MaxWithdrawAmount { get; set; } = 100_000_000m;

    /// <summary>Số tiền Admin rút lợi nhuận sàn tối thiểu (VNĐ).</summary>
    public decimal AdminProfitMinWithdrawAmount { get; set; } = 50_000m;

    /// <summary>Giới hạn trần hợp lệ cho lệnh cọc / webhook đơn lẻ (VNĐ).</summary>
    public decimal MaxLedgerCommandAmount { get; set; } = 10_000_000_000m;

    /// <summary>Giới hạn trần hợp lệ cho lệnh Escrow (VNĐ).</summary>
    public decimal MaxEscrowCommandAmount { get; set; } = 50_000_000_000m;

    /// <summary>Tỷ lệ phí sàn tối đa cho phép khi giải ngân Escrow (0..1).</summary>
    public decimal MaxAllowedFeeRatio { get; set; } = 0.50m;
}
