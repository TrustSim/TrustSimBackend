using TrustSimBackend.Domain.Entities.Financial;

namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Dịch vụ giải phóng hoặc tịch thu tiền cọc cam kết bán (SellerListingDeposit) một cách idempotent,
/// dùng chung cho cả Application Command Handlers và Infrastructure Background Workers theo chuẩn Clean Architecture.
/// </summary>
public interface ISellerListingDepositService
{
    /// <summary>
    /// Hoàn trả cọc cam kết bán cho Người bán một cách an toàn và idempotent (kiểm tra SELLER-LOCK-{auctionId} và SELLER-REL-{auctionId}).
    /// </summary>
    /// <returns>True nếu thực sự đã hạch toán giải phóng cọc, False nếu không có cọc hoặc đã giải phóng trước đó.</returns>
    Task<bool> TryReleaseSellerListingDepositAsync(
        Wallet? sellerWallet,
        Guid auctionId,
        decimal sellerDeposit,
        DateTime utcNow,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tịch thu cọc cam kết bán của Người bán và bồi thường cho Người mua một cách an toàn và idempotent.
    /// </summary>
    /// <returns>True nếu thực sự đã hạch toán tịch thu cọc, False nếu không có cọc hoặc đã xử lý trước đó.</returns>
    Task<bool> TryForfeitSellerListingDepositAsync(
        Wallet? sellerWallet,
        Wallet? buyerWallet,
        Guid auctionId,
        Guid tradeId,
        decimal sellerDeposit,
        DateTime utcNow,
        CancellationToken cancellationToken = default);
}
