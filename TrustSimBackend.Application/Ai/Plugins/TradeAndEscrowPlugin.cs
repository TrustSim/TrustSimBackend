using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Application.Ai.Plugins;

/// <summary>
/// Plugin giải đáp chính sách giao dịch đảm bảo (Escrow), giữ tiền an toàn và tính toán biểu phí sàn/đặt cọc.
/// </summary>
public class TradeAndEscrowPlugin
{
    private readonly PlatformFeeSettings _feeSettings;
    private readonly SellerDepositSettings _depositSettings;

    public TradeAndEscrowPlugin(
        IOptions<PlatformFeeSettings> feeOptions,
        IOptions<SellerDepositSettings> depositOptions)
    {
        _feeSettings = feeOptions.Value;
        _depositSettings = depositOptions.Value;
    }
    [KernelFunction, Description("Giải thích luồng quy trình giao dịch đảm bảo (Escrow) mặc định, sang tên đổi chủ tại điểm giao dịch nhà mạng và giải quyết tranh chấp. Hãy kết hợp gọi QueryFengShuiKnowledge nếu cần đối chiếu thời hạn giao dịch, mức cọc hoặc % hoa hồng từ tài liệu quy định mới nhất.")]
    public string GetEscrowAndSafetyPolicy()
    {
        return JsonSerializer.Serialize(new
        {
            title = "Quy trình Giao dịch Đảm bảo TrustSim Escrow",
            steps = new[]
            {
                "1. Người mua nạp tiền và đặt cọc/thanh toán giữ tiền trong ví ký quỹ TrustSim.",
                "2. Người bán và người mua cùng ra điểm giao dịch nhà mạng (Viettel/Mobi/Vina) để làm thủ tục sang tên chính chủ.",
                "3. Hệ thống xác thực eKYC/PKI hợp đồng điện tử và Telco API kiểm tra sim đã đổi chủ thành công.",
                "4. Sàn TrustSim tự động mở khóa tiền chuyển cho Người bán. An toàn tuyệt đối 100% không lo lừa đảo."
            },
            disputeProtection = "Nếu bên bán không sang tên hoặc sim có tranh chấp, tiền cọc sẽ được hoàn trả 100% cho người mua.",
            ragNotice = "Các thông số cụ thể mới nhất (thời hạn giao dịch, tỷ lệ hoa hồng sàn, quy định đặt cọc chi tiết) có thể nằm trong kho tài liệu chính sách RAG — hãy gọi QueryFengShuiKnowledge để kiểm tra trước khi kết luận."
        });
    }

    [KernelFunction, Description("Tính toán chính xác phí sàn giao dịch và số tiền cọc cần thiết khi mua hoặc đấu giá một số SIM.")]
    public string CalculateTradeFees(
        [Description("Mức giá giao dịch của số SIM (VND)")] decimal price)
    {
        decimal feeRate = price switch
        {
            > 500_000_000 => 0.02m, // 2% cho sim trên 500tr
            > 100_000_000 => 0.03m, // 3%
            _ => _feeSettings.DefaultFeePercent
        };

        decimal feeAmount = price * feeRate;
        decimal depositRequired = price * _depositSettings.DepositRate;

        return JsonSerializer.Serialize(new
        {
            price = price,
            feeRatePercentage = (feeRate * 100) + "%",
            feeAmount = feeAmount,
            depositRequired = depositRequired,
            netSellerReceives = price - feeAmount
        });
    }
}
