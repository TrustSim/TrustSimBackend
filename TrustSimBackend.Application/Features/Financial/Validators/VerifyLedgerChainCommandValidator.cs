using FluentValidation;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Financial.Validators;

public class VerifyLedgerChainCommandValidator : AbstractValidator<VerifyLedgerChainCommand>
{
    public VerifyLedgerChainCommandValidator(IOptions<QueryLimitSettings> queryLimitsOptions)
    {
        var limits = queryLimitsOptions.Value;

        RuleFor(v => v.FromSequence)
            .GreaterThanOrEqualTo(1).WithMessage("Sequence bắt đầu kiểm tra phải từ 1.");

        RuleFor(v => v.Limit)
            .InclusiveBetween(1, limits.ManualChainVerifyMaxLimit)
            .WithMessage($"Số lượng bản ghi kiểm tra mỗi lần phải từ 1 đến {limits.ManualChainVerifyMaxLimit:N0}.");
    }
}
