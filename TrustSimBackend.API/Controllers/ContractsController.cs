using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TrustSimBackend.API.Controllers.Common;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Helpers;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.API.Controllers;

/// <summary>
/// Controller quản lý quy trình xem trước, cấp phát OTP, ký số hợp đồng điện tử chuyển nhượng SIM và tích hợp chữ ký số từ xa VNPT SmartCA.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class ContractsController : BaseApiController
{
    /// <summary>
    /// Xem trước nội dung hợp đồng chuyển nhượng SIM 3 bên (dạng HTML) và trạng thái ký của Bên Mua / Bên Bán.
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    [HttpGet("{tradeId:guid}/preview")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<ContractPreviewDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetContractPreview([FromRoute] Guid tradeId)
    {
        var result = await Mediator.Send(new GetContractPreviewQuery(tradeId, CurrentUserId, IsAdmin));
        return Ok(ApiResponse<ContractPreviewDto>.SuccessResult(result, "Lấy nội dung xem trước hợp đồng thành công."));
    }

    /// <summary>
    /// Tải tệp tin hợp đồng PDF chuyển nhượng quyền sử dụng SIM (Chuyển hướng trực tiếp tới CDN Cloud Supabase Storage).
    /// Yêu cầu xác thực tài khoản có thẩm quyền (Bên Mua, Bên Bán hoặc Quản trị viên sàn) qua Header hoặc Query ?token=...
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    [HttpGet("{tradeId:guid}/download")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadContractPdf([FromRoute] Guid tradeId)
    {
        var unitOfWork = HttpContext.RequestServices.GetRequiredService<IUnitOfWork>();
        var trade = await unitOfWork.TradeTransactions.GetByIdAsync(tradeId);
        if (trade == null)
        {
            return NotFound(ApiResponse<object>.FailureResult($"Không tìm thấy giao dịch chuyển nhượng có ID '{tradeId}'."));
        }

        var isBuyer = trade.BuyerId == CurrentUserId;
        var isSeller = trade.SellerId == CurrentUserId;

        if (!isBuyer && !isSeller && !IsAdmin)
        {
            return StatusCode(StatusCodes.Status403Forbidden, 
                ApiResponse<object>.FailureResult("Bạn không có quyền tải hoặc xem hợp đồng của giao dịch này."));
        }

        var docUrl = trade.TransferContract?.DocumentUrl;
        if (string.IsNullOrWhiteSpace(docUrl))
        {
            return NotFound(ApiResponse<object>.FailureResult("Hợp đồng chưa được niêm phong hoặc tệp PDF chưa sẵn sàng."));
        }

        if (docUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) 
            || docUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Redirect(docUrl);
        }

        return NotFound(ApiResponse<object>.FailureResult("Đường dẫn tệp hợp đồng không hợp lệ."));
    }

    /// <summary>
    /// Tải tệp tin Phiếu xác nhận kết quả đấu giá / Phiếu chốt giá trúng điện tử (Văn bản 1) từ CDN Cloud Supabase Storage.
    /// Yêu cầu xác thực tài khoản có thẩm quyền (Bên Mua, Bên Bán hoặc Quản trị viên sàn).
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    [HttpGet("{tradeId:guid}/winning-notice")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadWinningNoticePdf([FromRoute] Guid tradeId)
    {
        var unitOfWork = HttpContext.RequestServices.GetRequiredService<IUnitOfWork>();
        var trade = await unitOfWork.TradeTransactions.GetByIdAsync(tradeId);
        if (trade == null)
        {
            return NotFound(ApiResponse<object>.FailureResult($"Không tìm thấy giao dịch chuyển nhượng có ID '{tradeId}'."));
        }

        var isBuyer = trade.BuyerId == CurrentUserId;
        var isSeller = trade.SellerId == CurrentUserId;

        if (!isBuyer && !isSeller && !IsAdmin)
        {
            return StatusCode(StatusCodes.Status403Forbidden, 
                ApiResponse<object>.FailureResult("Bạn không có quyền tải hoặc xem phiếu chốt giá trúng của giao dịch này."));
        }

        var noticeUrl = trade.TransferContract?.WinningNoticeUrl;
        if (string.IsNullOrWhiteSpace(noticeUrl))
        {
            var preview = await Mediator.Send(new GetContractPreviewQuery(tradeId, CurrentUserId, IsAdmin));
            noticeUrl = preview.WinningNoticeUrl;
        }

        if (string.IsNullOrWhiteSpace(noticeUrl))
        {
            return NotFound(ApiResponse<object>.FailureResult("Phiếu chốt giá trúng điện tử chưa sẵn sàng hoặc giao dịch không hợp lệ."));
        }

        if (noticeUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) 
            || noticeUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Redirect(noticeUrl);
        }

        return NotFound(ApiResponse<object>.FailureResult("Đường dẫn tệp phiếu chốt giá trúng không hợp lệ."));
    }

    /// <summary>
    /// Xem trước nội dung Biên bản nghiệm thu và thanh lý giao dịch điện tử (Văn bản 3 dạng HTML).
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    [HttpGet("{tradeId:guid}/liquidation/preview")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<LiquidationPreviewDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetLiquidationPreview([FromRoute] Guid tradeId)
    {
        var result = await Mediator.Send(new GetLiquidationPreviewQuery(tradeId, CurrentUserId, IsAdmin, IsConsultant));
        return Ok(ApiResponse<LiquidationPreviewDto>.SuccessResult(result, "Lấy nội dung xem trước biên bản thanh lý thành công."));
    }

    /// <summary>
    /// Tải tệp tin Biên bản nghiệm thu và thanh lý giao dịch điện tử (Văn bản 3) đã niêm phong từ CDN Supabase Storage.
    /// Yêu cầu xác thực tài khoản có thẩm quyền (Bên Mua, Bên Bán hoặc Quản trị viên sàn).
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    [HttpGet("{tradeId:guid}/liquidation/download")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadLiquidationPdf([FromRoute] Guid tradeId)
    {
        var unitOfWork = HttpContext.RequestServices.GetRequiredService<IUnitOfWork>();
        var trade = await unitOfWork.TradeTransactions.GetByIdAsync(tradeId);
        if (trade == null)
        {
            return NotFound(ApiResponse<object>.FailureResult($"Không tìm thấy giao dịch chuyển nhượng có ID '{tradeId}'."));
        }

        if (!SimTransferMappingHelper.HasProofReviewAccess(trade, CurrentUserId, IsAdmin, IsConsultant))
        {
            return StatusCode(StatusCodes.Status403Forbidden, 
                ApiResponse<object>.FailureResult("Bạn không có quyền tải hoặc xem biên bản thanh lý của giao dịch này."));
        }

        var liqUrl = trade.TransferContract?.LiquidationDocumentUrl;
        if (string.IsNullOrWhiteSpace(liqUrl))
        {
            return NotFound(ApiResponse<object>.FailureResult("Biên bản nghiệm thu và thanh lý chưa được niêm phong hoặc tệp chưa sẵn sàng."));
        }

        if (liqUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) 
            || liqUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Redirect(liqUrl);
        }

        return NotFound(ApiResponse<object>.FailureResult("Đường dẫn tệp biên bản thanh lý không hợp lệ."));
    }

    /// <summary>
    /// Gửi mã xác thực OTP qua Email cho Bên Mua hoặc Bên Bán để phục vụ ký hợp đồng.
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    [HttpPost("{tradeId:guid}/send-otp")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SendOtpResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SendSigningOtp([FromRoute] Guid tradeId)
    {
        var result = await Mediator.Send(new SendContractSigningOtpCommand(tradeId, CurrentUserId));
        return Ok(ApiResponse<SendOtpResponseDto>.SuccessResult(result, "Mã OTP ký hợp đồng đã được gửi đến email của bạn."));
    }

    /// <summary>
    /// Ký xác nhận hợp đồng điện tử bằng mã OTP Email (kèm lưu vết kiểm toán IP, User-Agent, SHA-256 OTP).
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    /// <param name="request">Chứa mã OTP 6 chữ số.</param>
    [HttpPost("{tradeId:guid}/sign")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SignContractResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SignContract([FromRoute] Guid tradeId, [FromBody] SignContractRequest request)
    {
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var userAgent = Request.Headers.UserAgent.ToString();

        var command = new SignContractWithOtpCommand(
            TradeId: tradeId,
            UserId: CurrentUserId,
            OtpCode: request.OtpCode,
            IpAddress: ipAddress,
            UserAgent: userAgent);

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SignContractResultDto>.SuccessResult(result, result.Message));
    }

    /// <summary>
    /// Ký hợp đồng điện tử In-App bằng Mã PIN 6 số + Chữ ký vẽ tay + SoftHSMv2 (không cần CCCD/SĐT/SmartCA).
    /// </summary>
    [HttpPost("{tradeId:guid}/inapp-sign")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SignContractResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> InAppSignContract(
        [FromRoute] Guid tradeId,
        [FromBody] InAppSignContractRequest request)
    {
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var userAgent = Request.Headers.UserAgent.ToString();

        var command = new SignContractInAppCommand(
            TradeId: tradeId,
            UserId: CurrentUserId,
            Pin: request.Pin,
            SignatureImageBase64: request.SignatureImageBase64,
            Strokes: request.Strokes,
            IpAddress: ipAddress,
            UserAgent: userAgent);

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SignContractResultDto>.SuccessResult(result, result.Message));
    }

    /// <summary>
    /// [VNPT SmartCA] Lấy danh sách chứng thư số đang hoạt động của thuê bao (v1/credentials/get_certificate).
    /// </summary>
    [HttpGet("{tradeId:guid}/smartca/certificates")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<SmartCaCertificateDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetSmartCaCertificates(
        [FromRoute] Guid tradeId,
        [FromQuery] string? citizenId = null,
        [FromQuery] string? serialNumber = null)
    {
        var query = new GetSmartCaCertificatesQuery(
            TradeId: tradeId,
            UserId: CurrentUserId,
            CitizenId: citizenId,
            SerialNumber: serialNumber);

        var result = await Mediator.Send(query);
        return Ok(ApiResponse<IReadOnlyList<SmartCaCertificateDto>>.SuccessResult(
            result,
            "Lấy danh sách chứng thư số VNPT SmartCA thành công."));
    }

    /// <summary>
    /// [VNPT SmartCA] Khởi tạo giao dịch ký số hợp đồng điện tử chuyển nhượng SIM (v1/signatures/sign hoặc v2/signatures/sign).
    /// </summary>
    [HttpPost("{tradeId:guid}/smartca/sign")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<InitiateSmartCaContractSignResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> InitiateSmartCaContractSign(
        [FromRoute] Guid tradeId,
        [FromBody] InitiateSmartCaSignRequest? request)
    {
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var userAgent = Request.Headers.UserAgent.ToString();

        var command = new InitiateSmartCaContractSignCommand(
            TradeId: tradeId,
            UserId: CurrentUserId,
            CitizenId: request?.CitizenId,
            SerialNumber: request?.SerialNumber,
            UserPassword: request?.Password,
            Otp: request?.Otp,
            IpAddress: ipAddress,
            UserAgent: userAgent);

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<InitiateSmartCaContractSignResultDto>.SuccessResult(
            result,
            "Đã gửi yêu cầu ký số tới VNPT SmartCA. Vui lòng xác nhận trên ứng dụng VNPT SmartCA."));
    }

    /// <summary>
    /// [VNPT SmartCA] Khôi phục phiên ký số đang chờ xác nhận của người dùng hiện tại cho hợp đồng (nếu còn hạn).
    /// </summary>
    [HttpGet("{tradeId:guid}/smartca/pending")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<InitiateSmartCaContractSignResultDto?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPendingSmartCaSign([FromRoute] Guid tradeId)
    {
        var result = await Mediator.Send(new GetPendingSmartCaSignQuery(tradeId, CurrentUserId));
        return Ok(ApiResponse<InitiateSmartCaContractSignResultDto?>.SuccessResult(
            result,
            result != null
                ? "Đã khôi phục phiên ký số VNPT SmartCA đang chờ xác nhận."
                : "Không có phiên ký số VNPT SmartCA nào đang chờ."));
    }

    /// <summary>
    /// [VNPT SmartCA] Chủ động kiểm tra trạng thái giao dịch ký số và hoàn tất ghi nhận chữ ký khi người dùng đã xác nhận trên App.
    /// </summary>
    [HttpPost("{tradeId:guid}/smartca/sign/{tranCode}/check")]
    [HttpPost("{tradeId:guid}/smartca/transactions/{tranCode}/check-status")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SignContractResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CheckSmartCaSignStatus(
        [FromRoute] Guid tradeId,
        [FromRoute] string tranCode)
    {
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var userAgent = Request.Headers.UserAgent.ToString();

        var command = new CompleteSmartCaContractSignCommand(
            TranCodeOrTransactionId: tranCode,
            TradeId: tradeId,
            UserId: CurrentUserId,
            IpAddress: ipAddress,
            UserAgent: userAgent);

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SignContractResultDto>.SuccessResult(result, result.Message));
    }

    /// <summary>
    /// [VNPT SmartCA Webhook] Nhận kết quả ký số bất đồng bộ từ máy chủ VNPT SmartCA sau khi thuê bao xác nhận trên App (Mục 3.5 Tài liệu SmartCA v4.0).
    /// </summary>
    [HttpPost("smartca/webhook")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ApiResponse<SignContractResultDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SmartCaWebhook([FromBody] SmartCaWebhookRequest request)
    {
        var key = !string.IsNullOrWhiteSpace(request.TranCode)
            ? request.TranCode!
            : (request.TransactionId ?? string.Empty);

        var firstFile = request.SignedFiles?.FirstOrDefault();

        var command = new CompleteSmartCaContractSignCommand(
            TranCodeOrTransactionId: key,
            WebhookSignatureValueBase64: firstFile?.SignatureValue,
            WebhookDocId: firstFile?.DocId,
            WebhookStatusCode: request.StatusCode,
            IpAddress: HttpContext.Connection.RemoteIpAddress?.ToString() ?? "vnpt-smartca-webhook",
            UserAgent: Request.Headers.UserAgent.ToString(),
            WebhookSpId: request.SpId);

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SignContractResultDto>.SuccessResult(result, result.Message));
    }

    /// <summary>
    /// Kiểm định tính toàn vẹn và xác minh mật mã chữ ký số PAdES X.509 (cùng bằng chứng VNPT SmartCA của hai bên) trên tệp tin hợp đồng PDF phía máy chủ.
    /// Chỉ trả về IsValid = true khi đối chiếu SHA-256, xác minh PAdES trên chính tệp PDF đã niêm phong và bằng chứng SmartCA đều hợp lệ.
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng.</param>
    /// <param name="request">Chứa mã hash SHA-256 do client tính từ file PDF.</param>
    [HttpPost("{tradeId:guid}/verify-integrity")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<VerifyContractIntegrityResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> VerifyIntegrity([FromRoute] Guid tradeId, [FromBody] VerifyContractIntegrityRequest request)
    {
        var unitOfWork = HttpContext.RequestServices.GetRequiredService<IUnitOfWork>();
        var trade = await unitOfWork.TradeTransactions.GetByIdAsync(tradeId);
        if (trade == null)
        {
            return NotFound(ApiResponse<object>.FailureResult("Không tìm thấy giao dịch chuyển nhượng."));
        }

        var isBuyer = trade.BuyerId == CurrentUserId;
        var isSeller = trade.SellerId == CurrentUserId;
        if (!isBuyer && !isSeller && !IsAdmin)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                ApiResponse<object>.FailureResult("Bạn không có quyền xác minh toàn vẹn hợp đồng của giao dịch này."));
        }

        var contract = trade.TransferContract;
        if (contract == null || contract.ContractStatus != ContractStatus.FULLY_SIGNED)
        {
            return Ok(ApiResponse<VerifyContractIntegrityResponse>.SuccessResult(new VerifyContractIntegrityResponse(
                IsValid: false,
                DocumentStatus: contract?.ContractStatus.ToString() ?? "NONE",
                ExpectedDocumentHash: contract?.DocumentHash,
                ProvidedSha256: request.ClientSha256,
                HashMatched: false,
                PadesSignatureSerial: null,
                PadesSignatureHash: null,
                TsaTimestamp: null,
                TsaAuthority: null,
                SealedAt: null,
                IsAutoEnforced: false,
                TotalSignatures: contract?.DigitalSignatures.Count ?? 0,
                Message: "Hợp đồng chưa được niêm phong hoàn tất chữ ký số PAdES X.509."
            ), "Hợp đồng chưa được niêm phong hoàn tất."));
        }

        var expectedHash = contract.DocumentHash?.Trim().ToLowerInvariant() ?? string.Empty;
        var clientHash = request.ClientSha256?.Trim().ToLowerInvariant() ?? string.Empty;
        var isClientHashMatch = !string.IsNullOrEmpty(clientHash) && string.Equals(expectedHash, clientHash, StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrEmpty(clientHash))
        {
            return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: false,
                "⚠️ Cần cung cấp mã hash SHA-256 của tệp PDF để đối chiếu và xác minh toàn vẹn."));
        }

        if (!isClientHashMatch)
        {
            return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: false,
                "🚨 CẢNH BÁO VI PHẠM: Tệp tin hợp đồng đã bị chỉnh sửa hoặc can thiệp! Mã băm SHA-256 không khớp với bản niêm phong gốc."));
        }

        // 1. Tải tệp PDF đã niêm phong trên phía máy chủ để xác minh chữ ký số PAdES thực tế (không chỉ so sánh hash)
        var (sealedPdfBytes, fetchError) = await FetchSealedContractPdfAsync(contract.DocumentUrl, HttpContext.RequestAborted);
        if (sealedPdfBytes == null || sealedPdfBytes.Length == 0)
        {
            return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: isClientHashMatch,
                $"⚠️ Đối chiếu SHA-256 trùng khớp nhưng không thể xác minh chữ ký số PAdES phía máy chủ: {fetchError ?? "không tải được tệp PDF đã niêm phong."}"));
        }

        var actualSealedPdfHash = Convert.ToHexString(SHA256.HashData(sealedPdfBytes)).ToLowerInvariant();
        if (!string.Equals(actualSealedPdfHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: false,
                "🚨 CẢNH BÁO VI PHẠM: Tệp PDF lưu trữ trên hệ thống có mã SHA-256 không khớp với hồ sơ niêm phong gốc."));
        }

        // 2. Với hợp đồng ký bình thường (không tự động cưỡng chế), xác minh bằng chứng chữ ký của cả Bên Mua và Bên Bán
        //    (hỗ trợ cả luồng In-App SoftHSMv2 lẫn VNPT SmartCA cũ).
        string? expectedSmartCaRawHash = null;
        if (!contract.IsAutoEnforced)
        {
            var isInAppMobileContract =
                contract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.BUYER && string.Equals(s.AuthMethod, "SOFTHSM_MOBILE", StringComparison.OrdinalIgnoreCase)) &&
                contract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.SELLER && string.Equals(s.AuthMethod, "SOFTHSM_MOBILE", StringComparison.OrdinalIgnoreCase));

            if (isInAppMobileContract)
            {
                var mobileSigningService = HttpContext.RequestServices.GetService<IUserMobileSigningService>();
                var (inAppValid, inAppHash, inAppError) = await VerifyInAppMobilePartyEvidenceAsync(
                    contract, mobileSigningService, HttpContext.RequestAborted);
                if (!inAppValid)
                {
                    return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: true,
                        $"🚨 Xác minh bằng chứng chữ ký số SoftHSM Mobile thất bại: {inAppError}"));
                }
                expectedSmartCaRawHash = inAppHash;
            }
            else
            {
                var signatureVerifier = HttpContext.RequestServices.GetService<ISmartCaSignatureVerifier>();
                var (smartCaValid, smartCaSignedHash, smartCaError) = VerifySmartCaPartyEvidence(contract, signatureVerifier);
                if (!smartCaValid)
                {
                    return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: true,
                        $"🚨 Xác minh bằng chứng chữ ký số VNPT SmartCA thất bại: {smartCaError}"));
                }
                expectedSmartCaRawHash = smartCaSignedHash;
            }

            // Nếu bản chụp PDF gốc vẫn còn trong kho phiên dùng chung, đối chiếu bổ sung mã băm snapshot với SmartCA SignedDocumentHash
            var sessionStore = HttpContext.RequestServices.GetService<ISmartCaSessionStore>();
            if (sessionStore != null)
            {
                try
                {
                    var snapshot = await sessionStore.GetContractSnapshotAsync(trade.Id, HttpContext.RequestAborted);
                    if (snapshot != null && snapshot.RawPdfBytes.Length > 0)
                    {
                        var snapshotHash = Convert.ToHexString(SHA256.HashData(snapshot.RawPdfBytes)).ToLowerInvariant();
                        if (!string.Equals(snapshotHash, expectedSmartCaRawHash, StringComparison.OrdinalIgnoreCase))
                        {
                            return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: true,
                                "🚨 CẢNH BÁO VI PHẠM: Bản chụp PDF gốc không khớp với mã băm tài liệu đã ký VNPT SmartCA."));
                        }
                    }
                }
                catch
                {
                    // Kho snapshot chỉ có TTL ngắn hạn; ràng buộc mật mã chính vẫn được xác minh từ PAdES /Reason trên tệp PDF đã niêm phong.
                }
            }
        }

        // 3. Xác minh mật mã chữ ký số PAdES nhúng trên chính tệp PDF đã niêm phong VÀ ràng buộc tới đúng mã băm tài liệu gốc đã ký SmartCA
        var pdfSigningService = HttpContext.RequestServices.GetService<IPdfSigningService>();
        if (pdfSigningService == null)
        {
            return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: true,
                "⚠️ Dịch vụ xác minh chữ ký số PAdES phía máy chủ chưa được cấu hình, không thể xác nhận tính hợp lệ mật mã."));
        }

        var padesCheck = await pdfSigningService.VerifyPdfPadesAsync(
            sealedPdfBytes,
            contract.PadesSignatureSerial,
            expectedRawDocumentHash: expectedSmartCaRawHash,
            cancellationToken: HttpContext.RequestAborted);

        if (!padesCheck.IsValid)
        {
            return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: false, hashMatched: true,
                $"🚨 Xác minh chữ ký số PAdES phía máy chủ thất bại: {padesCheck.ErrorMessage}"));
        }

        var successMessage = "✅ HỢP ĐỒNG HỢP LỆ VÀ NGUYÊN BẢN! Đã đối chiếu SHA-256, xác minh mật mã chữ ký niêm phong PAdES X.509 trên tệp PDF phía máy chủ và xác nhận ràng buộc khớp với bằng chứng chữ ký VNPT SmartCA của cả hai bên.";
        return Ok(BuildIntegrityResponse(contract, request.ClientSha256, isValid: true, hashMatched: true, successMessage));
    }

    private static ApiResponse<VerifyContractIntegrityResponse> BuildIntegrityResponse(
        TransferContract contract,
        string? providedSha256,
        bool isValid,
        bool hashMatched,
        string message)
    {
        var response = new VerifyContractIntegrityResponse(
            IsValid: isValid,
            DocumentStatus: contract.ContractStatus.ToString(),
            ExpectedDocumentHash: contract.DocumentHash,
            ProvidedSha256: providedSha256,
            HashMatched: hashMatched,
            PadesSignatureSerial: contract.PadesSignatureSerial,
            PadesSignatureHash: contract.PadesSignatureHash,
            TsaTimestamp: contract.TsaTimestamp,
            TsaAuthority: contract.TsaAuthority,
            SealedAt: contract.SealedAt,
            IsAutoEnforced: contract.IsAutoEnforced,
            TotalSignatures: contract.DigitalSignatures.Count,
            Message: message
        );

        return ApiResponse<VerifyContractIntegrityResponse>.SuccessResult(response, message);
    }

    private async Task<(byte[]? PdfBytes, string? ErrorMessage)> FetchSealedContractPdfAsync(
        string? documentUrl,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(documentUrl))
        {
            return (null, "Hợp đồng không có đường dẫn tệp PDF đã niêm phong.");
        }

        try
        {
            if (documentUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || documentUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var httpClientFactory = HttpContext.RequestServices.GetService<IHttpClientFactory>();
                using var fallbackClient = httpClientFactory == null ? new HttpClient { Timeout = TimeSpan.FromSeconds(10) } : null;
                var client = httpClientFactory != null ? httpClientFactory.CreateClient("ContractIntegrityVerifier") : fallbackClient!;
                using var response = await client.GetAsync(documentUrl, ct);
                if (!response.IsSuccessStatusCode)
                {
                    return (null, $"Kho lưu trữ trả về HTTP {(int)response.StatusCode} khi tải tệp PDF niêm phong.");
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                return bytes.Length > 0 ? (bytes, null) : (null, "Tệp PDF tải về từ kho lưu trữ bị rỗng.");
            }

            if (System.IO.File.Exists(documentUrl))
            {
                var bytes = await System.IO.File.ReadAllBytesAsync(documentUrl, ct);
                return bytes.Length > 0 ? (bytes, null) : (null, "Tệp PDF cục bộ bị rỗng.");
            }

            return (null, "Đường dẫn tệp PDF niêm phong không hợp lệ hoặc không truy cập được.");
        }
        catch (Exception ex)
        {
            return (null, $"Lỗi khi tải tệp PDF đã niêm phong: {ex.Message}");
        }
    }

    private static (bool IsValid, string? SignedDocumentHash, string? ErrorMessage) VerifySmartCaPartyEvidence(
        TransferContract contract,
        ISmartCaSignatureVerifier? signatureVerifier)
    {
        if (signatureVerifier == null)
        {
            return (false, null, "Thiếu dịch vụ xác minh chữ ký VNPT SmartCA phía máy chủ.");
        }

        var smartCaSignatures = contract.DigitalSignatures
            .Where(s => string.Equals(s.AuthMethod, "VNPT_SMARTCA", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var buyerSig = smartCaSignatures.FirstOrDefault(s => s.SignatureRole == SignatureRole.BUYER);
        var sellerSig = smartCaSignatures.FirstOrDefault(s => s.SignatureRole == SignatureRole.SELLER);
        if (buyerSig == null || sellerSig == null)
        {
            return (false, null, "Thiếu bằng chứng chữ ký VNPT SmartCA của Bên Mua hoặc Bên Bán.");
        }

        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sig in new[] { buyerSig, sellerSig })
        {
            var signedHash = TryExtractAuditProperty(sig.AuditMetadataJson, "SignedDocumentHash");
            var certDataBase64 = TryExtractAuditProperty(sig.AuditMetadataJson, "CertificateDataBase64");
            var serialNumber = TryExtractAuditProperty(sig.AuditMetadataJson, "SerialNumber");

            if (string.IsNullOrWhiteSpace(signedHash) || signedHash.Trim().Length != 64)
            {
                return (false, null, $"Thiếu hoặc sai định dạng mã băm tài liệu đã ký (SignedDocumentHash) của {sig.SignatureRole}.");
            }

            if (string.IsNullOrWhiteSpace(certDataBase64) || string.IsNullOrWhiteSpace(serialNumber))
            {
                return (false, null, $"Thiếu chứng thư số X.509 hoặc số serial trong bằng chứng ký SmartCA của {sig.SignatureRole}.");
            }

            if (string.IsNullOrWhiteSpace(sig.CryptographicSignature))
            {
                return (false, null, $"Thiếu dữ liệu chữ ký mật mã SmartCA của {sig.SignatureRole}.");
            }

            var normalizedHash = signedHash.Trim().ToLowerInvariant();
            hashes.Add(normalizedHash);

            var check = signatureVerifier.Verify(
                sig.CryptographicSignature,
                normalizedHash,
                certDataBase64,
                serialNumber,
                sig.SignedAt);

            if (!check.IsValid)
            {
                return (false, null, $"Chữ ký VNPT SmartCA của {sig.SignatureRole} không hợp lệ: {check.ErrorMessage}");
            }
        }

        if (hashes.Count != 1)
        {
            return (false, null, "Bên Mua và Bên Bán không ký trên cùng một mã băm tài liệu PDF.");
        }

        return (true, hashes.First(), null);
    }

    private static async Task<(bool IsValid, string? SignedDocumentHash, string? ErrorMessage)> VerifyInAppMobilePartyEvidenceAsync(
        TransferContract contract,
        IUserMobileSigningService? mobileSigningService,
        CancellationToken ct)
    {
        if (mobileSigningService == null)
        {
            return (false, null, "Thiếu dịch vụ xác minh chữ ký SoftHSM Mobile phía máy chủ.");
        }

        var inAppSigs = contract.DigitalSignatures
            .Where(s => string.Equals(s.AuthMethod, "SOFTHSM_MOBILE", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var buyerSig = inAppSigs.FirstOrDefault(s => s.SignatureRole == SignatureRole.BUYER);
        var sellerSig = inAppSigs.FirstOrDefault(s => s.SignatureRole == SignatureRole.SELLER);
        if (buyerSig == null || sellerSig == null)
        {
            return (false, null, "Thiếu bằng chứng chữ ký SoftHSM Mobile của Bên Mua hoặc Bên Bán.");
        }

        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sig in new[] { buyerSig, sellerSig })
        {
            var signedHash = TryExtractAuditProperty(sig.AuditMetadataJson, "SignedDocumentHash");
            var hsmKeyLabel = TryExtractAuditProperty(sig.AuditMetadataJson, "HsmKeyLabel");

            if (string.IsNullOrWhiteSpace(signedHash) || signedHash.Trim().Length != 64)
            {
                return (false, null, $"Thiếu SignedDocumentHash hợp lệ của {sig.SignatureRole}.");
            }

            if (string.IsNullOrWhiteSpace(hsmKeyLabel) || string.IsNullOrWhiteSpace(sig.CryptographicSignature))
            {
                return (false, null, $"Thiếu HsmKeyLabel hoặc chữ ký mật mã của {sig.SignatureRole}.");
            }

            var normalizedHash = signedHash.Trim().ToLowerInvariant();
            hashes.Add(normalizedHash);

            var valid = await mobileSigningService.VerifyUserSignatureAsync(
                hsmKeyLabel, normalizedHash, sig.CryptographicSignature, sig.PublicKey, ct);

            if (!valid)
            {
                return (false, null, $"Chữ ký SoftHSM Mobile của {sig.SignatureRole} không hợp lệ.");
            }
        }

        if (hashes.Count != 1)
        {
            return (false, null, "Bên Mua và Bên Bán không ký trên cùng một mã băm tài liệu PDF.");
        }

        return (true, hashes.First(), null);
    }

    private static string? TryExtractAuditProperty(string? auditMetadataJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(auditMetadataJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(auditMetadataJson);
            if (doc.RootElement.TryGetProperty(propertyName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
            // Bỏ qua metadata JSON hỏng
        }

        return null;
    }
}
