using FluentValidation;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Financial.Validators;

public class CreateDepositCommandValidator : AbstractValidator<CreateDepositCommand>
{
    public CreateDepositCommandValidator(IOptions<WalletLimitSettings> walletLimitsOptions)
    {
        var limits = walletLimitsOptions.Value;

        RuleFor(v => v.UserId)
            .NotEmpty().WithMessage("UserId không được để trống.");

        RuleFor(v => v.Amount)
            .GreaterThanOrEqualTo(limits.MinDepositAmount).WithMessage($"Số tiền nạp tối thiểu là {limits.MinDepositAmount:N0} VNĐ.")
            .LessThanOrEqualTo(limits.MaxDepositAmount).WithMessage($"Số tiền nạp tối đa mỗi lần là {limits.MaxDepositAmount:N0} VNĐ.")
            .Must(a => a == Math.Floor(a)).WithMessage("Số tiền nạp phải là số nguyên VNĐ (không có phần thập phân).");

        RuleFor(v => v.Note)
            .MaximumLength(255).WithMessage("Ghi chú không được vượt quá 255 ký tự.")
            .When(v => !string.IsNullOrEmpty(v.Note));
    }
}

