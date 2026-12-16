using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;

/// <summary>
/// Hỗ trợ mở phạm vi khóa phiên đấu giá tùy chọn cho DelayJob handler khi được tiêm từ DI.
/// </summary>
internal static class DelayJobSettlementScopeExtensions
{
    internal static async Task<IAuctionSettlementScope?> BeginOptionalAsync(
        this IAuctionSettlementScopeFactory? settlementScopes,
        Guid auctionId,
        CancellationToken cancellationToken)
        => settlementScopes != null
            ? await settlementScopes.BeginAsync(auctionId, cancellationToken)
            : null;
}
