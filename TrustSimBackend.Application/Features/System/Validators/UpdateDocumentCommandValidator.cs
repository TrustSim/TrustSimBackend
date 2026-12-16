using FluentValidation;
using TrustSimBackend.Application.Features.System.DTOs.Requests;

namespace TrustSimBackend.Application.Features.System.Validators;

public class UpdateDocumentCommandValidator : AbstractValidator<UpdateDocumentCommand>
{
    public UpdateDocumentCommandValidator()
    {
        RuleFor(v => v.Id)
            .NotEmpty().WithMessage("Id tài liệu không được để trống.");

        RuleFor(v => v.DocumentName)
            .NotEmpty().WithMessage("Tên tài liệu không được để trống.")
            .MaximumLength(250).WithMessage("Tên tài liệu không vượt quá 250 ký tự.");

        RuleFor(v => v.DocumentType)
            .IsInEnum().When(v => v.DocumentType.HasValue)
            .WithMessage("Loại tài liệu không hợp lệ.");
    }
}
