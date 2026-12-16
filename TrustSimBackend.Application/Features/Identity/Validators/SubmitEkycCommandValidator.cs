using FluentValidation;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Identity.Validators;

public class SubmitEkycCommandValidator : AbstractValidator<SubmitEkycVerificationCommand>
{
    private readonly string[] _allowedExtensions = { ".jpg", ".jpeg", ".png", ".webp" };

    public SubmitEkycCommandValidator(IOptions<UploadLimitSettings> uploadLimitsOptions)
    {
        var maxFileSizeInBytes = uploadLimitsOptions.Value.EkycMaxFileBytes;
        var maxMb = Math.Round(maxFileSizeInBytes / (1024d * 1024d), 2);

        RuleFor(x => x.UserId)
            .NotEmpty().WithMessage("UserId không được để trống.");

        RuleFor(x => x.FrontCardImage)
            .NotNull().WithMessage("Ảnh mặt trước CMND/CCCD là bắt buộc.")
            .Must(file => file != null && file.Length > 0).WithMessage("Ảnh mặt trước không được rỗng.")
            .Must(file => file != null && file.Length <= maxFileSizeInBytes).WithMessage($"Kích thước ảnh mặt trước tối đa là {maxMb}MB.")
            .Must(file => file != null && _allowedExtensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant()))
            .WithMessage("Định dạng ảnh mặt trước không hợp lệ (chỉ chấp nhận JPG, JPEG, PNG, WEBP).");

        RuleFor(x => x.SelfieImage)
            .NotNull().WithMessage("Ảnh chân dung selfie là bắt buộc.")
            .Must(file => file != null && file.Length > 0).WithMessage("Ảnh chân dung selfie không được rỗng.")
            .Must(file => file != null && file.Length <= maxFileSizeInBytes).WithMessage($"Kích thước ảnh selfie tối đa là {maxMb}MB.")
            .Must(file => file != null && _allowedExtensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant()))
            .WithMessage("Định dạng ảnh selfie không hợp lệ (chỉ chấp nhận JPG, JPEG, PNG, WEBP).");

        When(x => x.BackCardImage != null, () =>
        {
            RuleFor(x => x.BackCardImage!)
                .Must(file => file.Length <= maxFileSizeInBytes).WithMessage($"Kích thước ảnh mặt sau tối đa là {maxMb}MB.")
                .Must(file => _allowedExtensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant()))
                .WithMessage("Định dạng ảnh mặt sau không hợp lệ (chỉ chấp nhận JPG, JPEG, PNG, WEBP).");
        });
    }
}
