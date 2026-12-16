using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.Auction.Strategies;

/// <summary>
/// Strategy cho đấu giá kiểu English (giá tăng dần).
/// Quy tắc: Người tham gia trả giá cao hơn giá hiện tại ít nhất MinimumBidIncrement.
/// Hỗ trợ Anti-Sniping: gia hạn thêm giờ khi có bid sát thời điểm kết thúc.
/// </summary>
public class EnglishAuctionStrategy : IAuctionStrategy
{
    private readonly AuctionDefaultSettings _auctionDefaults;

    public EnglishAuctionStrategy(IOptions<AuctionDefaultSettings> auctionDefaultOptions)
    {
        _auctionDefaults = auctionDefaultOptions.Value;
    }

    public AuctionType AuctionType => AuctionType.ENGLISH;

    public void ValidateRule(CreateAuctionCommand request)
    {
        if (request.MinimumBidIncrement <= 0)
            throw new BadRequestException(
                "Đấu giá kiểu English (giá tăng dần) yêu cầu mức tăng giá tối thiểu (MinimumBidIncrement) phải lớn hơn 0.");
    }

    public AuctionRule BuildRule(Guid auctionId, CreateAuctionCommand request)
    {
        return new AuctionRule
        {
            Id = Guid.NewGuid(),
            AuctionId = auctionId,
            // English-specific
            MinimumBidIncrement = request.MinimumBidIncrement,
            MaxStepMultiplier = request.MaxStepMultiplier > 0 ? request.MaxStepMultiplier : _auctionDefaults.DefaultMaxStepMultiplier,
            PaymentGracePeriodHours = request.PaymentGracePeriodHours > 0 ? request.PaymentGracePeriodHours : _auctionDefaults.DefaultPaymentGracePeriodHours,
            PaymentGracePeriodMinutes = request.PaymentGracePeriodMinutes.HasValue && request.PaymentGracePeriodMinutes.Value > 0
                ? request.PaymentGracePeriodMinutes.Value
                : (request.PaymentGracePeriodHours > 0 ? request.PaymentGracePeriodHours : _auctionDefaults.DefaultPaymentGracePeriodHours) * 60,
            // Dutch-specific fields: không áp dụng
            DutchDecreaseAmount = 0,
            DutchDecreaseIntervalSeconds = 0,
            // Common fields
            DepositAmount = request.DepositAmount,
            MaximumBidCountPerParticipant = request.MaximumBidCountPerParticipant,
            MaximumBidCountPerMinute = request.MaximumBidCountPerMinute,
            MinimumBidIntervalSeconds = request.MinimumBidIntervalSeconds,
            ExtensionThresholdSeconds = request.ExtensionThresholdSeconds,
            ExtensionDurationSeconds = request.ExtensionDurationSeconds,
            // Anti-Shill & Bid Shielding
            MarginPercentage = request.MarginPercentage > 0 ? request.MarginPercentage : _auctionDefaults.DefaultMarginPercentage,
            MaxPriceGapRatioForRunnerUp = request.MaxPriceGapRatioForRunnerUp > 0 ? request.MaxPriceGapRatioForRunnerUp : _auctionDefaults.MaxPriceGapRatioForRunnerUp,
            MinimumUniqueBiddersForRunnerUp = request.MinimumUniqueBiddersForRunnerUp > 0 ? request.MinimumUniqueBiddersForRunnerUp : _auctionDefaults.MinimumUniqueBiddersForRunnerUp,
            RequireSellerApprovalForRunnerUp = request.RequireSellerApprovalForRunnerUp,
            RequireMinTwoParticipants = request.RequireMinTwoParticipants,
            // Seller Listing Deposit & Signing Grace Period
            SellerDepositAmount = request.SellerDepositAmount,
            SellerDepositRate = request.SellerDepositRate > 0 ? request.SellerDepositRate : _auctionDefaults.DefaultSellerDepositRate,
            SigningGracePeriodHours = request.SigningGracePeriodHours > 0 ? request.SigningGracePeriodHours : _auctionDefaults.DefaultSigningGracePeriodHours,
            SigningGracePeriodMinutes = request.SigningGracePeriodMinutes.HasValue && request.SigningGracePeriodMinutes.Value > 0
                ? request.SigningGracePeriodMinutes.Value
                : (request.SigningGracePeriodHours > 0 ? request.SigningGracePeriodHours : _auctionDefaults.DefaultSigningGracePeriodHours) * 60,
            IsActive = true
        };
    }

    public decimal GetInitialCurrentPrice(CreateAuctionCommand request)
        => request.StartingPrice; // Giá khởi điểm là giá thấp nhất, tăng dần
}
