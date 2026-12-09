using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TrustSimBackend.API.Controllers.Common;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.DTOs.Responses;
using TrustSimBackend.Application.Features.Users.DTOs;
using TrustSimBackend.Application.Features.Users.Queries;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;

namespace TrustSimBackend.API.Controllers;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class UsersController : BaseApiController
{
    /// <summary>
    /// Người dùng gửi hồ sơ eKYC tự động tích hợp AI AWS Rekognition (Tải lên ảnh CCCD mặt trước, mặt sau và ảnh chân dung Selfie).
    /// </summary>
    [HttpPost("kyc/submit-ekyc")]
    [Authorize]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(ApiResponse<EkycVerificationResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SubmitEkyc([FromForm] SubmitEkycRequest request)
    {
        var command = new SubmitEkycVerificationCommand(
            request.FrontCardImage,
            request.BackCardImage,
            request.SelfieImage,
            CurrentUserId
        );

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<EkycVerificationResultDto>.SuccessResult(result, result.Message));
    }

    /// <summary>
    /// Ghi nhận xác nhận của người dùng và trả về kết quả tự động hoặc trạng thái chờ đối soát.
    /// </summary>
    [HttpPost("kyc/confirm-ekyc")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<UserProfileDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ConfirmEkyc([FromBody] ConfirmEkycRequest request)
    {
        var command = new ConfirmEkycCommand(request.VerificationId, CurrentUserId, request.ReviewedData, request.ExpectedVersion, request.Accepted);
        var result = await Mediator.Send(command);
        var message = result.VerificationStatus == VerificationStatus.VERIFIED
            ? "Hồ sơ eKYC đã được xác thực tự động thành công."
            : "Thông tin xác nhận chưa khớp dữ liệu OCR trên giấy tờ hoặc chưa đạt ngưỡng nhận diện khuôn mặt (80%). Vui lòng chụp lại ảnh CCCD/selfie rõ nét và nộp lại.";
        return Ok(ApiResponse<UserProfileDto>.SuccessResult(result, message));
    }

    /// <summary>
    /// Tra cứu trạng thái chữ ký số VNPT SmartCA của người dùng hiện tại (dùng cho Mobile App sau khi hoàn tất eKYC).
    /// </summary>
    [HttpGet("me/smartca-status")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<UserSmartCaStatusDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMySmartCaStatus()
    {
        var result = await Mediator.Send(new GetUserSmartCaStatusQuery(CurrentUserId));
        return Ok(ApiResponse<UserSmartCaStatusDto>.SuccessResult(result, "Lấy thông tin trạng thái chứng thư số SmartCA thành công."));
    }

    // =========================================================================
    // MÃ PIN 6 SỐ & QUẢN LÝ CHỮ KÝ SỐ IN-APP (1-N, CHỈ 1 CHỮ KÝ KÍCH HOẠT)
    // =========================================================================

    [HttpGet("me/pin/status")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<PinStatusDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPinStatus()
    {
        var result = await Mediator.Send(new GetPinStatusQuery(CurrentUserId));
        return Ok(ApiResponse<PinStatusDto>.SuccessResult(result, "Lấy trạng thái mã PIN thành công."));
    }

    [HttpPost("me/pin/setup")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<PinStatusDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SetupPin([FromBody] SetupPinRequest request)
    {
        var result = await Mediator.Send(new SetupPinCommand(CurrentUserId, request.Pin));
        return Ok(ApiResponse<PinStatusDto>.SuccessResult(result, "Thiết lập mã PIN thành công."));
    }

    [HttpPost("me/pin/change")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<PinStatusDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ChangePin([FromBody] ChangePinRequest request)
    {
        var result = await Mediator.Send(new ChangePinCommand(CurrentUserId, request.OldPin, request.NewPin));
        return Ok(ApiResponse<PinStatusDto>.SuccessResult(result, "Đổi mã PIN thành công."));
    }

    [HttpPost("me/pin/verify")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<bool>), StatusCodes.Status200OK)]
    public async Task<IActionResult> VerifyPin([FromBody] VerifyPinRequest request)
    {
        var result = await Mediator.Send(new VerifyPinCommand(CurrentUserId, request.Pin));
        return Ok(ApiResponse<bool>.SuccessResult(result, "Xác thực mã PIN thành công."));
    }

    [HttpGet("me/signing-eligibility")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SigningEligibilityDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMySigningEligibility()
    {
        var result = await Mediator.Send(new GetMySigningEligibilityQuery(CurrentUserId));
        return Ok(ApiResponse<SigningEligibilityDto>.SuccessResult(result, "Lấy điều kiện đấu giá & ký số thành công."));
    }

    [HttpGet("me/signatures")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<UserDigitalSignatureDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMySignatures()
    {
        var result = await Mediator.Send(new GetMySignaturesQuery(CurrentUserId));
        return Ok(ApiResponse<IReadOnlyList<UserDigitalSignatureDto>>.SuccessResult(result, "Lấy danh sách chữ ký số thành công."));
    }

    [HttpPost("me/signatures")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<UserDigitalSignatureDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> CreateMySignature([FromBody] CreateUserSignatureRequest request)
    {
        var command = new CreateUserSignatureCommand(
            CurrentUserId,
            request.SignatureName,
            request.Pin,
            request.ActivateImmediately,
            request.RequireHandwrittenMatch,
            request.BaselineSignatureImageBase64,
            request.BaselineStrokes);

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<UserDigitalSignatureDto>.SuccessResult(result, "Tạo chữ ký số thành công."));
    }

    [HttpPut("me/signatures/{signatureId:guid}")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<UserDigitalSignatureDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateMySignature(
        [FromRoute] Guid signatureId,
        [FromBody] UpdateUserSignatureRequest request)
    {
        var command = new UpdateUserSignatureCommand(
            CurrentUserId,
            signatureId,
            request.SignatureName,
            request.Pin,
            request.RequireHandwrittenMatch,
            request.BaselineSignatureImageBase64,
            request.BaselineStrokes);

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<UserDigitalSignatureDto>.SuccessResult(result, "Cập nhật chữ ký số thành công."));
    }

    [HttpPost("me/signatures/{signatureId:guid}/activate")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<UserDigitalSignatureDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ActivateMySignature(
        [FromRoute] Guid signatureId,
        [FromBody] PinActionRequest request)
    {
        var result = await Mediator.Send(new ActivateUserSignatureCommand(CurrentUserId, signatureId, request.Pin));
        return Ok(ApiResponse<UserDigitalSignatureDto>.SuccessResult(result, "Kích hoạt chữ ký số thành công."));
    }

    [HttpDelete("me/signatures/{signatureId:guid}")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<bool>), StatusCodes.Status200OK)]
    public async Task<IActionResult> DeleteMySignature(
        [FromRoute] Guid signatureId,
        [FromBody] PinActionRequest request)
    {
        var result = await Mediator.Send(new DeleteUserSignatureCommand(CurrentUserId, signatureId, request.Pin));
        return Ok(ApiResponse<bool>.SuccessResult(result, "Xóa chữ ký số thành công."));
    }

    /// <summary>
    /// Lấy trạng thái hồ sơ KYC gần nhất của người dùng hiện tại
    /// </summary>
    [HttpGet("kyc/status")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<IdentityVerificationDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyKycStatus()
    {
        var result = await Mediator.Send(new GetMyKycStatusQuery(CurrentUserId));
        return Ok(ApiResponse<IdentityVerificationDto>.SuccessResult(result, "Lấy thông tin trạng thái KYC thành công."));
    }

    /// <summary>
    /// Lấy danh sách lịch sử tất cả các lần nộp hồ sơ KYC của người dùng hiện tại (lọc trạng thái, phân trang, sắp xếp)
    /// </summary>
    [HttpGet("kyc/history")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<IdentityVerificationDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMyKycHistory([FromQuery] UserKycHistoryQueryFilter filter)
    {
        var result = await Mediator.Send(new GetMyKycHistoryQuery(CurrentUserId, filter));
        return HandlePagedResult(result, "Lấy lịch sử xác minh KYC thành công.");
    }

    /// <summary>
    /// [Admin] Lấy danh sách các hồ sơ KYC (phân trang, sắp xếp, lọc đa tiêu chí)
    /// </summary>
    [HttpGet("admin/kyc")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<IdentityVerificationDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPendingKyc([FromQuery] AdminKycQueryFilter filter)
    {
        var result = await Mediator.Send(new GetPendingKycQuery(filter));
        return HandlePagedResult(result, "Lấy danh sách hồ sơ KYC thành công.");
    }

    /// <summary>
    /// [Admin] Xem chi tiết hồ sơ KYC kèm bằng chứng ảnh (CCCD, Selfie) và dữ liệu AI để thẩm định
    /// </summary>
    [HttpGet("admin/kyc/{verificationId:guid}")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<IdentityVerificationDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetKycDetail([FromRoute] Guid verificationId)
    {
        var result = await Mediator.Send(new GetKycVerificationDetailQuery(verificationId));
        return Ok(ApiResponse<IdentityVerificationDetailDto>.SuccessResult(result, "Lấy chi tiết hồ sơ xác minh KYC thành công."));
    }

    /// <summary>
    /// [Admin] Đã ngừng duyệt eKYC thủ công — hệ thống xác thực tự động qua Amazon Rekognition (ngưỡng ≥ 80%).
    /// </summary>
    [HttpPost("admin/kyc/{verificationId:guid}/review")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status410Gone)]
    public IActionResult ReviewKyc([FromRoute] Guid verificationId)
    {
        return StatusCode(
            StatusCodes.Status410Gone,
            ApiResponse<object>.FailureResult("Quy trình đối soát eKYC thủ công bởi quản trị viên đã ngừng hoạt động. Hệ thống hiện tự động duyệt eKYC bằng Amazon Rekognition (ngưỡng ≥ 80%)."));
    }

    /// <summary>
    /// [Admin] Lấy danh sách tài khoản thành viên trong hệ thống (phân trang, sắp xếp, lọc đa tiêu chí)
    /// </summary>
    [HttpGet("admin")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<AdminUserDetailDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> AdminGetUsers([FromQuery] AdminUsersQueryFilter filter)
    {
        var result = await Mediator.Send(new AdminGetUsersQuery(filter));
        return HandlePagedResult(result, "Lấy danh sách người dùng thành công.");
    }

    /// <summary>
    /// [Admin] Xem thông tin chi tiết một tài khoản (kèm hồ sơ, số dư ví, cặp khóa PKI)
    /// </summary>
    [HttpGet("admin/{id:guid}")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<AdminUserDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AdminGetUserById([FromRoute] Guid id)
    {
        var result = await Mediator.Send(new AdminGetUserByIdQuery(id));
        return Ok(ApiResponse<AdminUserDetailDto>.SuccessResult(result, "Lấy chi tiết người dùng thành công."));
    }

    /// <summary>
    /// [Admin] Tạo mới tài khoản nội bộ (Admin, Consultant, Đối tác...)
    /// </summary>
    [HttpPost("admin")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<AdminUserDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AdminCreateUser([FromBody] AdminCreateUserCommand command)
    {
        var result = await Mediator.Send(command);
        return Ok(ApiResponse<AdminUserDetailDto>.SuccessResult(result, "Tạo tài khoản thành công."));
    }

    /// <summary>
    /// [Admin] Cập nhật thông tin tài khoản, hồ sơ và vai trò người dùng
    /// </summary>
    [HttpPut("admin/{id:guid}")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<AdminUserDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AdminUpdateUser([FromRoute] Guid id, [FromBody] AdminUpdateUserCommand command)
    {
        var result = await Mediator.Send(command with { Id = id });
        return Ok(ApiResponse<AdminUserDetailDto>.SuccessResult(result, "Cập nhật tài khoản người dùng thành công."));
    }

    /// <summary>
    /// [Admin] Khóa hoặc Kích hoạt lại tài khoản người dùng
    /// </summary>
    [HttpPatch("admin/{id:guid}/status")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(ApiResponse<bool>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AdminToggleUserStatus([FromRoute] Guid id, [FromQuery] bool isActive)
    {
        var result = await Mediator.Send(new AdminToggleUserStatusCommand(id, isActive));
        var msg = isActive ? "Kích hoạt tài khoản thành công." : "Khóa tài khoản thành công.";
        return Ok(ApiResponse<bool>.SuccessResult(result, msg));
    }

    /// <summary>
    /// [Admin] Xuất danh sách người dùng ra file Excel (.xlsx) theo bộ lọc
    /// </summary>
    [HttpGet("admin/export")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> AdminExportUsers([FromQuery] AdminUsersQueryFilter filter)
    {
        var bytes = await Mediator.Send(new AdminExportUsersQuery(filter));
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Users_{DateTime.UtcNow:yyyyMMddHHmmss}.xlsx");
    }

    /// <summary>
    /// [Admin] Xuất danh sách báo cáo thẩm định KYC ra file Excel (.xlsx) theo bộ lọc
    /// </summary>
    [HttpGet("admin/kyc/export")]
    [Authorize(Roles = "ADMIN")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> AdminExportKyc([FromQuery] AdminKycQueryFilter filter)
    {
        var bytes = await Mediator.Send(new AdminExportKycQuery(filter));
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"KYC_Verifications_{DateTime.UtcNow:yyyyMMddHHmmss}.xlsx");
    }
}


