using System.Globalization;
using System.Text.Json;
using MediatR;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Identity.Constants;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Commands;

/// <summary>Seal the applicant's assertions and approve eligible Rekognition matches.</summary>
public class ConfirmEkycCommandHandler(
    IUnitOfWork unitOfWork,
    IOptions<AwsRekognitionSettings> settings) : IRequestHandler<ConfirmEkycCommand, UserProfileDto>
{
    public async Task<UserProfileDto> Handle(ConfirmEkycCommand request, CancellationToken cancellationToken)
    {
        var user = await unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản.");
        var profile = user.UserProfile ?? throw new NotFoundException("Không tìm thấy hồ sơ.");
        var verification = await unitOfWork.IdentityVerifications.GetByIdAsync(request.VerificationId, cancellationToken);
        if (verification == null || verification.UserProfileId != profile.Id)
            throw new NotFoundException("Không tìm thấy hồ sơ xác minh.");
        if (!request.Accepted || request.ReviewedData == null)
            throw new BadRequestException("Vui lòng xem lại thông tin và xác nhận trước khi gửi.");
        var reviewed = request.ReviewedData.NormalizeAndValidate();
        if (verification.UserConfirmedAt.HasValue)
        {
            if (EkycReviewedData.Read(verification.ReviewedDataJson) != reviewed)
                throw new BadRequestException("Hồ sơ đã gửi không thể chỉnh sửa. Vui lòng tạo hồ sơ mới.");
            // Safe retry after a lost response; never reapply or reopen the submission.
            return ToDto();
        }
        if (profile.VerificationStatus == VerificationStatus.VERIFIED)
            throw new IdentityAlreadyVerifiedException();
        if (verification.VerificationStatus != VerificationStatus.PENDING_VERIFICATION)
            throw new BadRequestException("Hồ sơ không còn được phép xác nhận.");
        if (!verification.ReviewExpiresAt.HasValue || verification.ReviewExpiresAt <= DateTime.UtcNow)
            throw new BadRequestException("Phiên xem lại đã hết hạn. Vui lòng chụp và phân tích lại giấy tờ.");
        if (request.ExpectedVersion == Guid.Empty || request.ExpectedVersion != verification.ReviewVersion)
            throw new BadRequestException("Hồ sơ đã thay đổi. Vui lòng tải lại trước khi gửi.");
        var latest = await unitOfWork.IdentityVerifications.GetLatestByUserIdAsync(user.Id, cancellationToken);
        if (latest?.Id != verification.Id)
            throw new BadRequestException("Đã có hồ sơ mới hơn. Vui lòng xác nhận hồ sơ mới nhất.");
        if (await unitOfWork.Users.ExistsByIdentityNumberAsync(reviewed.IdentityNumber, user.Id, cancellationToken))
        {
            var rejectedAt = DateTime.UtcNow;
            verification.VerificationStatus = VerificationStatus.REJECTED;
            verification.VerificationMethod = "AUTOMATED_DUPLICATE_IDENTITY_CHECK";
            verification.RejectionReason = IdentityRejectionMessages.DuplicateIdentitySubmitted;
            verification.VerifiedAt = rejectedAt;
            verification.ReviewVersion = Guid.NewGuid();
            verification.UpdatedDate = rejectedAt;

            profile.VerificationStatus = VerificationStatus.REJECTED;
            profile.KycVersion = Guid.NewGuid();
            profile.UpdatedDate = rejectedAt;

            unitOfWork.Users.Update(user);
            unitOfWork.IdentityVerifications.Update(verification);
            await unitOfWork.SaveChangesAsync(cancellationToken);

            throw new BadRequestException(IdentityRejectionMessages.DuplicateIdentitySubmitted);
        }
        var now = DateTime.UtcNow;
        var autoApproveThreshold = settings.Value.AutoApproveSimilarityThreshold > 0
            ? settings.Value.AutoApproveSimilarityThreshold
            : 80.0f;
        var meetsFaceThreshold = verification.FaceSimilarityScore >= autoApproveThreshold;
        var ocrMatches = MatchesStoredOcr(verification.OcrRawData, reviewed);
        var autoApprove = meetsFaceThreshold && ocrMatches;

        verification.ReviewedDataJson = JsonSerializer.Serialize(reviewed);
        verification.UserConfirmedAt = now;
        verification.ReviewVersion = Guid.NewGuid();
        verification.UpdatedDate = now;
        verification.VerificationMethod = IdentityVerification.AutomatedRekognitionMethod;

        if (autoApprove)
        {
            reviewed.ApplyTo(profile);
            verification.VerificationStatus = VerificationStatus.VERIFIED;
            verification.VerifiedAt = now;
            verification.VerifiedByUserId = null;
            verification.RejectionReason = null;
        }
        else
        {
            verification.VerificationStatus = VerificationStatus.REJECTED;
            verification.VerifiedAt = now;
            verification.VerifiedByUserId = null;
            verification.RejectionReason = !meetsFaceThreshold
                ? $"Độ tương đồng khuôn mặt không đạt yêu cầu ({verification.FaceSimilarityScore:F1}% < {autoApproveThreshold:F0}%). Vui lòng chụp lại ảnh rõ nét và nộp lại hồ sơ eKYC."
                : "Thông tin bạn xác nhận không khớp với dữ liệu trích xuất OCR trên CCCD hoặc ảnh giấy tờ thiếu thông tin. Vui lòng chụp lại ảnh CCCD rõ nét và nộp lại hồ sơ eKYC.";
        }

        profile.VerificationStatus = verification.VerificationStatus;
        profile.KycVersion = Guid.NewGuid();
        profile.UpdatedDate = now;
        unitOfWork.Users.Update(user);
        unitOfWork.IdentityVerifications.Update(verification);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return ToDto();

        UserProfileDto ToDto() => new()
        {
            UserId = user.Id, UserName = user.UserName ?? "", Email = user.Email ?? "",
            FullName = profile.FullName, PhoneNumber = profile.PhoneNumber, Address = profile.Address,
            AvatarImg = profile.AvatarImg, IdentityNumber = profile.IdentityNumber, DateOfBirth = profile.DateOfBirth,
            VerificationStatus = profile.VerificationStatus, Role = user.Role.ToString(), IsActive = user.IsActive,
            WalletBalance = user.Wallet?.AvailableBalance ?? 0
        };
    }

    private static bool MatchesStoredOcr(string? rawData, EkycReviewedData reviewed)
    {
        if (string.IsNullOrWhiteSpace(rawData)) return false;

        try
        {
            using var document = JsonDocument.Parse(rawData);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("extractedInfo", out var extracted)
                || extracted.ValueKind != JsonValueKind.Object)
                return false;

            if (!DateOnly.TryParseExact(ReadText("dateOfBirth"), "dd/MM/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var dateOfBirth))
                return false;

            var ocrData = new EkycReviewedData(
                ReadText("fullName"),
                ReadText("identityNumber"),
                dateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ReadText("placeOfResidence")).NormalizeAndValidate();
            return ocrData == reviewed;

            string ReadText(string property) =>
                extracted.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (BadRequestException)
        {
            return false;
        }
    }
}
