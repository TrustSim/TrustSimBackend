using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Enums;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Application.Features.Auction.Helpers;

/// <summary>
/// Helper dùng chung giúp kiểm tra điều kiện số lượng người đặt cọc mở phiên,
/// chuyển trạng thái phiên đấu giá sang ACTIVE và đóng băng nạp/rút ví người tham gia nhất quán.
/// </summary>
public static class AuctionActivationHelper
{
    /// <summary>
    /// Số người tham gia đặt cọc hợp lệ tối thiểu để mở phiên:
    /// - 2 nếu bật <c>RequireMinTwoParticipants</c>
    /// - 1 nếu tắt (mặc định cho cả phiên Anh và Hà Lan, tương thích ngược phiên cũ).
    /// </summary>
    public static int GetRequiredMinimumParticipants(AuctionEntity auction)
        => auction.AuctionRule?.RequireMinTwoParticipants == true ? 2 : 1;

    /// <summary>
    /// Đếm số tài khoản khác nhau đang có tư cách tham gia &amp; cọc hợp lệ tại thời điểm mở phiên.
    /// Loại trừ các người tham gia đã bị hủy/hoàn cọc/cấm hoặc có khoản cọc đã giải phóng.
    /// </summary>
    public static int CountValidDepositedParticipants(AuctionEntity auction)
    {
        if (auction.Participants == null || auction.Participants.Count == 0)
        {
            return 0;
        }

        var requiresDeposit = (auction.AuctionRule?.DepositAmount ?? 0m) > 0m;

        return auction.Participants
            .Where(p => !p.IsDeleted
                && p.UserAccountId != Guid.Empty
                && p.Status is ParticipantStatus.DEPOSIT_PAID or ParticipantStatus.REGISTERED
                && (!requiresDeposit
                    || p.Deposits == null
                    || p.Deposits.Count == 0
                    || p.Deposits.Any(d => d.DepositStatus == DepositStatus.LOCKED)))
            .Select(p => p.UserAccountId)
            .Distinct()
            .Count();
    }

    /// <summary>
    /// Kiểm tra phiên đấu giá có đủ số người tham gia đặt cọc hợp lệ tối thiểu để bắt đầu hay không.
    /// </summary>
    public static bool HasSufficientParticipantsToStart(AuctionEntity auction)
        => CountValidDepositedParticipants(auction) >= GetRequiredMinimumParticipants(auction);

    /// <summary>
    /// Chuyển trạng thái phiên sang ACTIVE (nếu đang SCHEDULE) và đóng băng ví các người tham gia trong suốt phiên.
    /// </summary>
    public static bool ActivateAndFreezeWallets(AuctionEntity auction)
    {
        var changed = false;

        if (auction.AuctionStatus == AuctionStatus.SCHEDULE)
        {
            auction.AuctionStatus = AuctionStatus.ACTIVE;
            auction.LockVersion++;
            changed = true;
        }

        if (auction.Participants == null)
        {
            return changed;
        }

        foreach (var participant in auction.Participants)
        {
            if (participant.Status is not (ParticipantStatus.DEPOSIT_PAID or ParticipantStatus.REGISTERED))
            {
                continue;
            }

            var wallet = participant.UserAccount?.Wallet;
            if (wallet != null && wallet.WalletStatus == WalletStatus.ACTIVE)
            {
                wallet.WalletStatus = WalletStatus.FROZEN;
                wallet.FrozenAt = DateTime.UtcNow;
                wallet.FrozenReason = $"Đang tham gia phiên đấu giá {auction.AuctionCode}.";
                wallet.LockVersion++;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Tạo job tiếp theo sau khi phiên chuyển sang ACTIVE (AUCTION_END cho English hoặc DUTCH_PRICE_DROP cho Dutch).
    /// </summary>
    public static AuctionDelayJob? BuildPostStartJob(AuctionEntity auction)
    {
        if (auction.AuctionType == AuctionType.DUTCH && auction.AuctionRule != null)
        {
            var interval = auction.AuctionRule.DutchDecreaseIntervalSeconds > 0
                ? auction.AuctionRule.DutchDecreaseIntervalSeconds
                : 60;

            return new AuctionDelayJob
            {
                AuctionId = auction.Id,
                JobType = AuctionDelayJobTypes.DUTCH_PRICE_DROP,
                ExecuteAt = auction.StartAt.AddSeconds(interval)
            };
        }

        if (auction.AuctionType == AuctionType.ENGLISH)
        {
            return new AuctionDelayJob
            {
                AuctionId = auction.Id,
                JobType = AuctionDelayJobTypes.AUCTION_END,
                ExecuteAt = auction.EndAt
            };
        }

        return null;
    }
}
