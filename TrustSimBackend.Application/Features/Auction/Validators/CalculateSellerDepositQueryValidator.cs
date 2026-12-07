using FluentValidation;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Auction.Validators;

/// <summary>
/// Validator đảm bảo giá khởi điểm tính tiền cọc người bán không âm.
/// </summary>
public class CalculateSellerDepositQueryValidator : AbstractValidator<CalculateSellerDepositQuery>
{
    public CalculateSellerDepositQueryValidator()
    {
        RuleFor(q => q.StartingPrice)
            .GreaterThanOrEqualTo(0m)
            .WithMessage("Giá khởi điểm không được là số âm.");
    }
}
