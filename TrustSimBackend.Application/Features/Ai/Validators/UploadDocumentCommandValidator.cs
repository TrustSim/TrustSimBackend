using FluentValidation;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Ai.Validators;

public class UploadDocumentCommandValidator : AbstractValidator<UploadDocumentCommand>
{
    private static readonly string[] AllowedExtensions = { ".pdf", ".txt", ".md", ".docx", ".html", ".htm", ".csv" };

    public UploadDocumentCommandValidator()
    {
        RuleFor(x => x.DocumentName)
            .MaximumLength(250)
            .When(x => !string.IsNullOrWhiteSpace(x.DocumentName))
            .WithMessage("Tên tài liệu không vượt quá 250 ký tự.");

        RuleFor(x => x.DocumentType)
            .IsInEnum().WithMessage("Loại tài liệu không hợp lệ.");

        RuleFor(x => x.File)
            .NotNull().WithMessage("Vui lòng đính kèm tệp tin tài liệu.")
            .Must(f => f.Length > 0).WithMessage("Tệp tin không được rỗng.")
            .Must(f => f.Length <= 50 * 1024 * 1024).WithMessage("Kích thước tệp không được vượt quá 50MB.")
            .Must(f => AllowedExtensions.Contains(Path.GetExtension(f.FileName).ToLowerInvariant()))
            .WithMessage($"Định dạng tệp không được hỗ trợ. Vui lòng tải lên file: {string.Join(", ", AllowedExtensions)}");
    }
}
