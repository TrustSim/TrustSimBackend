using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Identity.Constants;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Identity.Commands;

/// <summary>
/// Handler xử lý quy trình eKYC tự động tích hợp AWS Rekognition (OCR + Face Detection + Face Matching)
/// kết hợp đối soát thông tin hồ sơ, tự động khởi tạo cặp khóa ký số PKI RSA-2048 và dọn dẹp ảnh tạm thời.
/// </summary>
public class SubmitEkycVerificationCommandHandler : IRequestHandler<SubmitEkycVerificationCommand, EkycVerificationResultDto>
{
    private readonly IAwsRekognitionService _rekognitionService;
    private readonly ICloudStorageService _storageService;
    private readonly IPkiKeyService _pkiKeyService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly AwsRekognitionSettings _settings;
    private readonly ILogger<SubmitEkycVerificationCommandHandler> _logger;

    public SubmitEkycVerificationCommandHandler(
        IAwsRekognitionService rekognitionService,
        ICloudStorageService storageService,
        IPkiKeyService pkiKeyService,
        IUnitOfWork unitOfWork,
        IOptions<AwsRekognitionSettings> settings,
        ILogger<SubmitEkycVerificationCommandHandler> logger)
    {
        _rekognitionService = rekognitionService;
        _storageService = storageService;
        _pkiKeyService = pkiKeyService;
        _unitOfWork = unitOfWork;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<EkycVerificationResultDto> Handle(SubmitEkycVerificationCommand request, CancellationToken cancellationToken)
    {
        // 1. Kiểm tra tài khoản & trạng thái hiện tại
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy tài khoản người dùng với ID '{request.UserId}'.");

        if (user.UserProfile == null)
        {
            throw new NotFoundException("Hồ sơ người dùng chưa được khởi tạo.");
        }

        if (user.UserProfile.VerificationStatus == VerificationStatus.VERIFIED)
        {
            throw new IdentityAlreadyVerifiedException();
        }

        var previous = await _unitOfWork.IdentityVerifications.GetLatestByUserIdAsync(user.Id, cancellationToken);
        if (previous != null && previous.VerificationStatus == VerificationStatus.PENDING_VERIFICATION)
        {
            // Đóng hồ sơ chờ cũ (bao gồm hồ sơ chờ đối soát thủ công trước đây hoặc draft hết hạn) để người dùng có thể nộp lại theo luồng eKYC tự động 80%
            var closedAt = DateTime.UtcNow;
            previous.VerificationStatus = VerificationStatus.REJECTED;
            previous.RejectionReason = previous.UserConfirmedAt.HasValue
                ? "Hồ sơ chờ đối soát cũ đã được đóng khi hệ thống chuyển sang xác thực eKYC tự động. Đã thay thế bằng hồ sơ mới."
                : "Phiên xác nhận trước đó đã được thay thế bởi hồ sơ eKYC mới.";
            previous.VerifiedAt = closedAt;
            previous.ReviewVersion = Guid.NewGuid();
            previous.UpdatedDate = closedAt;
            _unitOfWork.IdentityVerifications.Update(previous);
        }

        // 2. Chuyển đổi File sang byte[] để phân tích AI
        using var frontMs = new MemoryStream();
        await request.FrontCardImage.CopyToAsync(frontMs, cancellationToken);
        var frontBytes = frontMs.ToArray();

        using var selfieMs = new MemoryStream();
        await request.SelfieImage.CopyToAsync(selfieMs, cancellationToken);
        var selfieBytes = selfieMs.ToArray();

        byte[]? backBytes = null;
        if (request.BackCardImage != null)
        {
            using var backMs = new MemoryStream();
            await request.BackCardImage.CopyToAsync(backMs, cancellationToken);
            backBytes = backMs.ToArray();
        }

        // 3. Gọi AWS Rekognition DetectFaces để kiểm định ảnh Selfie
        var selfieValidation = await _rekognitionService.ValidateSelfieFaceAsync(selfieBytes, cancellationToken);
        if (selfieValidation.IsServiceError)
        {
            throw new KycServiceUnavailableException(selfieValidation.ErrorMessage ?? "Dịch vụ kiểm tra khuôn mặt AWS Rekognition tạm thời gián đoạn. Vui lòng thử lại sau.");
        }
        if (!selfieValidation.IsValid)
        {
            throw new KycImageQualityException(selfieValidation.ErrorMessage ?? "Ảnh selfie không đạt yêu cầu chất lượng.");
        }

        // 4. Gọi AWS Rekognition DetectText để OCR mặt trước thẻ căn cước
        var ocrResult = await _rekognitionService.ExtractDocumentTextAsync(frontBytes, cancellationToken);
        if (ocrResult.IsServiceError)
        {
            throw new KycServiceUnavailableException(ocrResult.ErrorMessage ?? "Dịch vụ nhận diện giấy tờ AWS Rekognition tạm thời gián đoạn. Vui lòng thử lại sau.");
        }
        if (ocrResult.IsInvalidImage)
        {
            throw new KycImageQualityException(ocrResult.ErrorMessage ?? "Ảnh CCCD không hợp lệ hoặc bị hỏng. Vui lòng chụp lại rõ nét.");
        }
        if (!ocrResult.IsSuccess)
        {
            throw new InvalidIdentityDocumentException("Không phân tích được giấy tờ. Vui lòng chụp lại rõ nét và thử lại.");
        }
        if (string.IsNullOrWhiteSpace(ocrResult.IdentityNumber))
        {
            throw new InvalidIdentityDocumentException("Không thể đọc được số CMND/CCCD từ hình ảnh cung cấp. Vui lòng chụp rõ nét hơn.");
        }

        // 5. Kiểm tra trùng lặp số CMND/CCCD với tài khoản khác đã xác thực trước khi so khớp/upload ảnh nhạy cảm
        var normalizedIdentityNumber = ocrResult.IdentityNumber.Trim().ToUpperInvariant();
        if (await _unitOfWork.Users.ExistsByIdentityNumberAsync(normalizedIdentityNumber, user.Id, cancellationToken))
        {
            var rejectedAt = DateTime.UtcNow;
            user.UserProfile.KycVersion = Guid.NewGuid();
            user.UserProfile.VerificationStatus = VerificationStatus.REJECTED;
            user.UserProfile.UpdatedDate = rejectedAt;
            _unitOfWork.Users.Update(user);

            var duplicateRejection = new IdentityVerification
            {
                Id = Guid.NewGuid(),
                UserProfileId = user.UserProfile.Id,
                FrontIdCardUrl = string.Empty,
                BackIdCardUrl = string.Empty,
                FaceSelfieUrl = string.Empty,
                FaceSimilarityScore = 0f,
                OcrRawData = ocrResult.RawJson,
                VerificationStatus = VerificationStatus.REJECTED,
                VerificationMethod = "AUTOMATED_DUPLICATE_IDENTITY_CHECK",
                RejectionReason = IdentityRejectionMessages.DuplicateIdentitySubmitted,
                SubmittedAt = rejectedAt,
                VerifiedAt = rejectedAt
            };

            await _unitOfWork.IdentityVerifications.AddAsync(duplicateRejection, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            throw new BadRequestException(IdentityRejectionMessages.DuplicateIdentitySubmitted);
        }

        // 8. Gọi AWS Rekognition CompareFaces (So khớp CCCD vs Selfie) với ngưỡng duy nhất >= 80%
        var autoApproveThreshold = _settings.AutoApproveSimilarityThreshold > 0 ? _settings.AutoApproveSimilarityThreshold : 80.0f;
        var faceMatch = await _rekognitionService.CompareFacesAsync(
            frontBytes, selfieBytes, autoApproveThreshold, cancellationToken);

        // Tách lỗi dịch vụ AWS / ảnh không hợp lệ khỏi kết luận độ tương đồng khuôn mặt thấp
        if (faceMatch.IsServiceError)
        {
            throw new KycServiceUnavailableException(faceMatch.ErrorMessage ?? "Dịch vụ so khớp khuôn mặt AWS Rekognition tạm thời gián đoạn. Vui lòng thử lại sau.");
        }
        if (faceMatch.IsInvalidImage)
        {
            throw new KycImageQualityException(faceMatch.ErrorMessage ?? "Ảnh CCCD hoặc selfie không hợp lệ hoặc không thấy rõ khuôn mặt trên thẻ. Vui lòng chụp lại.");
        }

        // 9. Tối ưu: Upload song song (Parallel Task.WhenAll) cả 3 ảnh lên Supabase Storage qua connection pool
        var frontExt = Path.GetExtension(request.FrontCardImage.FileName);
        if (string.IsNullOrWhiteSpace(frontExt)) frontExt = ".jpg";
        var frontUploadTask = _storageService.UploadImageBytesAsync(
            frontBytes, $"{Guid.NewGuid():N}{frontExt}", "kyc/front", request.FrontCardImage.ContentType ?? "image/jpeg", cancellationToken);

        var selfieExt = Path.GetExtension(request.SelfieImage.FileName);
        if (string.IsNullOrWhiteSpace(selfieExt)) selfieExt = ".jpg";
        var selfieUploadTask = _storageService.UploadImageBytesAsync(
            selfieBytes, $"{Guid.NewGuid():N}{selfieExt}", "kyc/selfie", request.SelfieImage.ContentType ?? "image/jpeg", cancellationToken);

        Task<string> backUploadTask;
        if (backBytes != null && request.BackCardImage != null)
        {
            var backExt = Path.GetExtension(request.BackCardImage.FileName);
            if (string.IsNullOrWhiteSpace(backExt)) backExt = ".jpg";
            backUploadTask = _storageService.UploadImageBytesAsync(
                backBytes, $"{Guid.NewGuid():N}{backExt}", "kyc/back", request.BackCardImage.ContentType ?? "image/jpeg", cancellationToken);
        }
        else
        {
            backUploadTask = Task.FromResult(string.Empty);
        }

        await Task.WhenAll(frontUploadTask, selfieUploadTask, backUploadTask);

        var frontUrl = await frontUploadTask;
        var selfieUrl = await selfieUploadTask;
        var backUrl = await backUploadTask;

        // 10. Động cơ Phân luồng Quyết định Hybrid
        user.UserProfile.KycVersion = Guid.NewGuid();
        _unitOfWork.Users.Update(user);
        var verification = new IdentityVerification
        {
            Id = Guid.NewGuid(),
            UserProfileId = user.UserProfile.Id,
            FrontIdCardUrl = frontUrl,
            BackIdCardUrl = backUrl,
            FaceSelfieUrl = selfieUrl,
            FaceSimilarityScore = faceMatch.SimilarityScore,
            OcrRawData = ocrResult.RawJson,
            ReviewExpiresAt = DateTime.UtcNow.AddMinutes(30),
            SubmittedAt = DateTime.UtcNow
        };

        string returnMessage;

        // Quy trình eKYC tự động dùng một ngưỡng duy nhất >= 80%:
        // - >= 80%: cho người dùng xem lại & xác nhận OCR để tự duyệt ngay
        // - < 80%: từ chối do khuôn mặt không khớp và lưu lịch sử điểm tương đồng
        if (faceMatch.IsMatched && faceMatch.SimilarityScore >= autoApproveThreshold)
        {
            verification.VerificationStatus = VerificationStatus.PENDING_VERIFICATION;
            verification.VerificationMethod = IdentityVerification.AutomatedRekognitionMethod;
            returnMessage = $"Ảnh đạt ngưỡng đối chiếu khuôn mặt tự động ({faceMatch.SimilarityScore:F1}% ≥ {autoApproveThreshold:F0}%). Vui lòng kiểm tra thông tin trên giấy tờ rồi bấm Xác nhận để hoàn tất eKYC.";
        }
        else
        {
            var rejectedAt = DateTime.UtcNow;
            verification.VerificationStatus = VerificationStatus.REJECTED;
            verification.VerificationMethod = IdentityVerification.AutomatedRekognitionMethod;
            verification.RejectionReason = $"Độ tương đồng khuôn mặt không đạt yêu cầu ({faceMatch.SimilarityScore:F1}% < {autoApproveThreshold:F0}%). Vui lòng chụp lại ảnh CCCD và selfie rõ nét hơn.";
            verification.VerifiedAt = rejectedAt;

            user.UserProfile.VerificationStatus = VerificationStatus.REJECTED;
            user.UserProfile.UpdatedDate = rejectedAt;
            _unitOfWork.Users.Update(user);

            await _unitOfWork.IdentityVerifications.AddAsync(verification, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            // Dọn dẹp tệp ảnh tạm thời
            await CleanupTempUploadsAsync(frontUrl, backUrl, selfieUrl);

            throw new KycFaceMismatchException(faceMatch.SimilarityScore);
        }

        await _unitOfWork.IdentityVerifications.AddAsync(verification, cancellationToken);
        try { await _unitOfWork.SaveChangesAsync(cancellationToken); }
        catch
        {
            await CleanupTempUploadsAsync(frontUrl, backUrl, selfieUrl);
            throw;
        }

        _logger.LogInformation("[eKYC Pha 1] Phân tích AI hoàn tất cho User {UserId}: VerificationId={VerificationId}, Score={Sim}%",
            user.Id, verification.Id, faceMatch.SimilarityScore);

        return new EkycVerificationResultDto
        {
            VerificationId = verification.Id,
            ReviewVersion = verification.ReviewVersion,
            ReviewExpiresAt = verification.ReviewExpiresAt,
            UserProfileId = user.UserProfile.Id,
            VerificationStatus = verification.VerificationStatus,
            IsAutoApproved = false,
            FaceSimilarityScore = faceMatch.SimilarityScore,
            ExtractedFullName = ocrResult.FullName ?? string.Empty,
            ExtractedIdentityNumber = ocrResult.IdentityNumber ?? string.Empty,
            ExtractedDateOfBirth = ocrResult.DateOfBirth,
            ExtractedAddress = ocrResult.Address ?? string.Empty,
            FrontCardUrl = _storageService.GetImageReadUrl(frontUrl),
            BackCardUrl = _storageService.GetImageReadUrl(backUrl),
            SelfieUrl = _storageService.GetImageReadUrl(selfieUrl),
            Message = returnMessage,
            SubmittedAt = verification.SubmittedAt
        };
    }

    private async Task CleanupTempUploadsAsync(params string[] fileUrls)
    {
        foreach (var url in fileUrls)
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                try
                {
                    await _storageService.DeleteFileAsync(url, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[eKYC] Không thể xóa tệp ảnh tạm thời: {Url}", url);
                }
            }
        }
    }
}
