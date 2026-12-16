using FluentValidation;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Features.System.DTOs.Requests;

namespace TrustSimBackend.Application.Features.System.Validators;

public class CreateDocumentCommandValidator : AbstractValidator<CreateDocumentCommand>
{
    public CreateDocumentCommandValidator()
    {
        RuleFor(v => v.DocumentName)
            .NotEmpty().WithMessage("Tên tài liệu không được để trống.")
            .MaximumLength(250).WithMessage("Tên tài liệu không vượt quá 250 ký tự.");

        RuleFor(v => v.LinkUrl)
            .NotEmpty().WithMessage("Đường dẫn tài liệu không được để trống.")
            .MaximumLength(1000).WithMessage("Đường dẫn tài liệu không vượt quá 1000 ký tự.")
            .Must(SafeUrlValidator.IsSafeHttpUrlSyntax)
            .WithMessage("Đường dẫn tài liệu phải là URL HTTP/HTTPS công khai hợp lệ.");

        RuleFor(v => v.DocumentType)
            .IsInEnum().WithMessage("Loại tài liệu không hợp lệ.");
    }
}
