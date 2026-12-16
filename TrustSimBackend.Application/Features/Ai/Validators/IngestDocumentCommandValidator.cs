using FluentValidation;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Ai.Validators;

public class IngestDocumentCommandValidator : AbstractValidator<IngestDocumentCommand>
{
    public IngestDocumentCommandValidator()
    {
        RuleFor(x => x.DocumentName)
            .NotEmpty().WithMessage("Tên tài liệu không được để trống.")
            .MaximumLength(250).WithMessage("Tên tài liệu không vượt quá 250 ký tự.");

        RuleFor(x => x.LinkUrl)
            .NotEmpty().WithMessage("Đường dẫn (URL) tài liệu không được để trống.")
            .MaximumLength(1000).WithMessage("Đường dẫn (URL) tài liệu không vượt quá 1000 ký tự.")
            .Must(SafeUrlValidator.IsSafeHttpUrlSyntax)
            .WithMessage("Đường dẫn (URL) tài liệu phải là URL HTTP/HTTPS công khai hợp lệ.");

        RuleFor(x => x.DocumentType)
            .IsInEnum().WithMessage("Loại tài liệu không hợp lệ.");
    }
}
