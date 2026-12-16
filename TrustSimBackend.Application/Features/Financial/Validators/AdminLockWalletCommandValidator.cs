using FluentValidation;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Financial.Validators;

/// <summary>
/// Validator cho lệnh Admin khóa toàn phần hoặc mở khóa ví người dùng.
/// </summary>
public class AdminLockWalletCommandValidator : AbstractValidator<AdminLockWalletCommand>
{
    public AdminLockWalletCommandValidator()
    {
        RuleFor(v => v.WalletId)
            .NotEmpty().WithMessage("WalletId không được để trống.");

        RuleFor(v => v.Reason)
            .NotEmpty().WithMessage("Vui lòng nhập lý do khóa hoặc mở khóa ví.")
            .MinimumLength(5).WithMessage("Lý do phải có ít nhất 5 ký tự.")
            .MaximumLength(500).WithMessage("Lý do không được vượt quá 500 ký tự.");
    }
}
