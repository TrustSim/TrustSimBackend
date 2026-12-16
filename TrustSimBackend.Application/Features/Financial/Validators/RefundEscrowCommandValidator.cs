using FluentValidation;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Financial.Validators;

public class RefundEscrowCommandValidator : AbstractValidator<RefundEscrowCommand>
{
    public RefundEscrowCommandValidator(IOptions<WalletLimitSettings> walletLimitsOptions)
    {
        var limits = walletLimitsOptions.Value;

        RuleFor(v => v.BuyerUserId)
            .NotEmpty().WithMessage("BuyerUserId không được để trống.");

        RuleFor(v => v.EscrowId)
            .NotEmpty().WithMessage("EscrowId không được để trống.");

        RuleFor(v => v.TotalEscrowAmount)
            .GreaterThan(0).WithMessage("Tổng số tiền hoàn trả Escrow phải lớn hơn 0 VNĐ.")
            .LessThanOrEqualTo(limits.MaxEscrowCommandAmount).WithMessage($"Tổng số tiền hoàn trả không vượt quá {limits.MaxEscrowCommandAmount:N0} VNĐ.")
            .Must(a => a == Math.Floor(a)).WithMessage("Tổng số tiền hoàn trả phải là số nguyên VNĐ.");

        RuleFor(v => v.RefundReason)
            .NotEmpty().WithMessage("Lý do hoàn trả tiền ký quỹ Escrow không được để trống.")
            .MinimumLength(5).WithMessage("Lý do hoàn trả phải có ít nhất 5 ký tự.")
            .MaximumLength(500).WithMessage("Lý do hoàn trả không vượt quá 500 ký tự.");
    }
}
