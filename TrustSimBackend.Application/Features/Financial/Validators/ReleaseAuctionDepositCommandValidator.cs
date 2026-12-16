using FluentValidation;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Financial.Validators;

public class ReleaseAuctionDepositCommandValidator : AbstractValidator<ReleaseAuctionDepositCommand>
{
    public ReleaseAuctionDepositCommandValidator(IOptions<WalletLimitSettings> walletLimitsOptions)
    {
        var limits = walletLimitsOptions.Value;

        RuleFor(v => v.UserId)
            .NotEmpty().WithMessage("UserId không được để trống.");

        RuleFor(v => v.AuctionId)
            .NotEmpty().WithMessage("AuctionId không được để trống.");

        RuleFor(v => v.AmountToRelease)
            .GreaterThan(0).WithMessage("Số tiền hoàn cọc phải lớn hơn 0 VNĐ.")
            .LessThanOrEqualTo(limits.MaxLedgerCommandAmount).WithMessage($"Số tiền hoàn cọc không vượt quá {limits.MaxLedgerCommandAmount:N0} VNĐ.")
            .Must(a => a == Math.Floor(a)).WithMessage("Số tiền hoàn cọc phải là số nguyên VNĐ.");

        RuleFor(v => v.Reason)
            .MaximumLength(500).WithMessage("Lý do hoàn cọc không vượt quá 500 ký tự.")
            .When(v => !string.IsNullOrEmpty(v.Reason));
    }
}
