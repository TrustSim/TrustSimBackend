using FluentValidation;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Identity.Validators;

public class UpdateAvatarCommandValidator : AbstractValidator<UpdateAvatarCommand>
{
    private readonly string[] _allowedExtensions = { ".jpg", ".jpeg", ".png", ".webp" };

    public UpdateAvatarCommandValidator(IOptions<UploadLimitSettings> uploadLimitsOptions)
    {
        var maxFileSizeInBytes = uploadLimitsOptions.Value.AvatarMaxFileBytes;
        var maxMb = Math.Round(maxFileSizeInBytes / (1024d * 1024d), 2);

        RuleFor(v => v.UserId)
            .NotEmpty().WithMessage("UserId không được để trống.");

        RuleFor(v => v.File)
            .NotNull().WithMessage("Tệp hình ảnh avatar là bắt buộc.")
            .Must(file => file != null && file.Length > 0).WithMessage("Tệp ảnh không được để trống.")
            .Must(file => file != null && file.Length <= maxFileSizeInBytes).WithMessage($"Kích thước ảnh avatar tối đa là {maxMb}MB.")
            .Must(file => file != null && _allowedExtensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant()))
            .WithMessage("Định dạng ảnh không hợp lệ (chỉ chấp nhận JPG, JPEG, PNG, WEBP).");
    }
}

