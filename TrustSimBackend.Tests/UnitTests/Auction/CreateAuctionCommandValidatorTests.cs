using FluentAssertions;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Validators;
using TrustSimBackend.Domain.Enums;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Auctions;

public class CreateAuctionCommandValidatorTests
{
    private readonly CreateAuctionCommandValidator _validator = new();

    private static CreateAuctionCommand BuildDutchCommand(
        decimal startingPrice = 5_000_000m,
        decimal reservePrice = 1_000_000m,
        decimal depositAmount = 500_000m)
    {
        var now = DateTime.UtcNow;
        return new CreateAuctionCommand(
            SimNumberId: Guid.NewGuid(),
            AuctionType: AuctionType.DUTCH,
            StartingPrice: startingPrice,
            ReservePrice: reservePrice,
            StartAt: now.AddHours(2),
            EndAt: now.AddHours(4),
            RegistrationStartAt: now.AddMinutes(10),
            RegistrationEndAt: now.AddHours(1),
            DutchDecreaseAmount: 100_000m,
            DutchDecreaseIntervalSeconds: 60f,
            DepositAmount: depositAmount);
    }

    [Fact]
    public async Task Validate_DutchAuction_WhenDepositExceedsReservePrice_ShouldFailWithExpectedMessage()
    {
        var command = BuildDutchCommand(
            startingPrice: 5_000_000m,
            reservePrice: 500_000m,
            depositAmount: 1_000_000m);

        var result = await _validator.ValidateAsync(command);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e =>
            e.PropertyName == nameof(CreateAuctionCommand.DepositAmount) &&
            e.ErrorMessage == "Trong đấu giá kiểu Hà Lan, số tiền đặt cọc (DepositAmount) phải nhỏ hơn hoặc bằng giá sàn (ReservePrice).");
    }

    [Theory]
    [InlineData(500_000, 1_000_000)]
    [InlineData(1_000_000, 1_000_000)]
    [InlineData(0, 1_000_000)]
    public async Task Validate_DutchAuction_WhenDepositIsLessThanOrEqualToReservePrice_ShouldPass(
        decimal depositAmount,
        decimal reservePrice)
    {
        var command = BuildDutchCommand(
            startingPrice: 5_000_000m,
            reservePrice: reservePrice,
            depositAmount: depositAmount);

        var result = await _validator.ValidateAsync(command);

        result.IsValid.Should().BeTrue();
    }
}
