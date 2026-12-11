using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TrustSimBackend.API.Controllers.Common;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Queries;

namespace TrustSimBackend.API.Controllers;

/// <summary>
/// Controller quản lý tiến trình bàn giao SIM, tiếp nhận bộ bằng chứng sang tên nhà mạng và xác nhận giải ngân Escrow.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class SimTransfersController : BaseApiController
{
    /// <summary>
    /// Lấy thông tin chi tiết tiến trình bàn giao SIM và trạng thái giải ngân Escrow của giao dịch.
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng SIM.</param>
    [HttpGet("{tradeId:guid}")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SimTransferDetailsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDetails([FromRoute] Guid tradeId)
    {
        var result = await Mediator.Send(new GetSimTransferDetailsQuery(tradeId, CurrentUserId, IsAdmin, IsConsultant));
        return Ok(ApiResponse<SimTransferDetailsDto>.SuccessResult(result, "Lấy thông tin tiến trình bàn giao SIM thành công."));
    }

    /// <summary>
    /// [Bên Bán / Bên Mua / Admin / Consultant đã nhận duyệt] Lấy chi tiết tiến trình bàn giao SIM dựa theo ID Phiên Đấu Giá (AuctionId).
    /// </summary>
    /// <param name="auctionId">ID của phiên đấu giá SIM.</param>
    [HttpGet("by-auction/{auctionId:guid}")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SimTransferDetailsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDetailsByAuction([FromRoute] Guid auctionId)
    {
        var result = await Mediator.Send(new GetSimTransferDetailsByAuctionQuery(auctionId, CurrentUserId, IsAdmin, IsConsultant));
        return Ok(ApiResponse<SimTransferDetailsDto>.SuccessResult(result, "Lấy thông tin tiến trình bàn giao SIM theo phiên đấu giá thành công."));
    }

    /// <summary>
    /// [Bên Bán / Bên Mua] Nộp bộ bằng chứng gồm nhiều hình ảnh sang tên SIM từ thiết bị (Multipart/Form-Data).
    /// Hỗ trợ IdempotencyKey qua Form hoặc Header (Idempotency-Key / X-Idempotency-Key) để chống nộp trùng.
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng SIM.</param>
    /// <param name="request">Danh sách ảnh, loại bằng chứng (SELLER_HANDOVER hoặc BUYER_RECEIPT), mô tả và IdempotencyKey.</param>
    [HttpPost("{tradeId:guid}/proofs")]
    [Authorize]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(ApiResponse<SimTransferDetailsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SubmitMultipleProofs([FromRoute] Guid tradeId, [FromForm] SubmitMultipleTransferProofsFormRequest request)
    {
        var idempotencyKey = ResolveIdempotencyKey(request.IdempotencyKey);
        var command = new SubmitMultipleTransferProofsCommand(
            TradeId: tradeId,
            UserId: CurrentUserId,
            Files: request.Files,
            ProofType: request.ProofType,
            Description: request.Description,
            IdempotencyKey: idempotencyKey
        );

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SimTransferDetailsDto>.SuccessResult(result, result.Message ?? "Nộp bộ bằng chứng thành công."));
    }

    /// <summary>
    /// [Bên Bán / Bên Mua] Nộp bộ bằng chứng gồm nhiều hình ảnh sang tên SIM theo ID Phiên Đấu Giá (AuctionId) (Multipart/Form-Data).
    /// Hỗ trợ IdempotencyKey qua Form hoặc Header (Idempotency-Key / X-Idempotency-Key) để chống nộp trùng.
    /// </summary>
    /// <param name="auctionId">ID của phiên đấu giá SIM.</param>
    /// <param name="request">Danh sách ảnh, loại bằng chứng (SELLER_HANDOVER hoặc BUYER_RECEIPT), mô tả và IdempotencyKey.</param>
    [HttpPost("by-auction/{auctionId:guid}/proofs")]
    [Authorize]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(ApiResponse<SimTransferDetailsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SubmitMultipleProofsByAuction([FromRoute] Guid auctionId, [FromForm] SubmitMultipleTransferProofsFormRequest request)
    {
        var idempotencyKey = ResolveIdempotencyKey(request.IdempotencyKey);
        var command = new SubmitMultipleTransferProofsByAuctionCommand(
            AuctionId: auctionId,
            UserId: CurrentUserId,
            Files: request.Files,
            ProofType: request.ProofType,
            Description: request.Description,
            IdempotencyKey: idempotencyKey
        );

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SimTransferDetailsDto>.SuccessResult(result, result.Message ?? "Nộp bộ bằng chứng theo phiên đấu giá thành công."));
    }

    /// <summary>
    /// [Bên Bán / Bên Mua] Thu hồi (hủy) bộ bằng chứng đang ở trạng thái PENDING để được phép tải lên bộ bằng chứng mới.
    /// Yêu cầu body chứa expectedVersion (>= 1) khi bật strict mode (breaking change phối hợp cùng web/mobile).
    /// </summary>
    /// <param name="transferProofId">ID của bộ bằng chứng (TransferProof) cần thu hồi.</param>
    /// <param name="request">Chứa expectedVersion và lý do thu hồi (tùy chọn).</param>
    [HttpPost("proofs/{transferProofId:guid}/withdraw")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SimTransferDetailsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> WithdrawProof(
        [FromRoute] Guid transferProofId,
        [FromBody] WithdrawTransferProofRequest? request = null)
    {
        var result = await Mediator.Send(new WithdrawTransferProofCommand(
            TransferProofId: transferProofId,
            UserId: CurrentUserId,
            ExpectedVersion: request?.ExpectedVersion,
            Reason: request?.Reason));
        return Ok(ApiResponse<SimTransferDetailsDto>.SuccessResult(result, result.Message ?? "Đã thu hồi bộ bằng chứng thành công."));
    }

    /// <summary>
    /// [Bên Bán / Bên Mua / Admin / Consultant] Tải trực tiếp nội dung ảnh trong bộ bằng chứng chuyển nhượng qua API (hỗ trợ mobile/ngrok).
    /// </summary>
    [HttpGet("proofs/{transferProofId:guid}/images/{imageId:guid}/content")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProofImageContent(
        [FromRoute] Guid transferProofId,
        [FromRoute] Guid imageId,
        CancellationToken cancellationToken)
    {
        var file = await Mediator.Send(
            new GetTransferProofImageContentQuery(transferProofId, imageId, CurrentUserId, IsAdmin || IsConsultant, IsConsultant && !IsAdmin),
            cancellationToken);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Content, file.ContentType);
    }

    /// <summary>
    /// [Admin / Consultant] Lấy danh sách toàn bộ các giao dịch chuyển nhượng đang chờ duyệt hồ sơ bằng chứng sang tên.
    /// </summary>
    /// <param name="auctionId">Lọc theo ID phiên đấu giá (tùy chọn).</param>
    /// <param name="keyword">Từ khóa tìm kiếm theo mã phiên, mã giao dịch, số SIM, tên người bán/mua (tùy chọn).</param>
    [HttpGet("admin/pending-reviews")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<List<PendingTransferReviewDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPendingReviews(
        [FromQuery] Guid? auctionId = null,
        [FromQuery] string? keyword = null)
    {
        var result = await Mediator.Send(new GetPendingTransferReviewsQuery(auctionId, keyword));
        return Ok(ApiResponse<List<PendingTransferReviewDto>>.SuccessResult(result, "Lấy danh sách hồ sơ chờ duyệt thành công."));
    }

    /// <summary>
    /// [Admin / Consultant] Lấy danh sách bộ bằng chứng chuyển nhượng chờ duyệt được gom nhóm theo Phiên đấu giá (Auction).
    /// </summary>
    /// <param name="auctionId">Lọc theo ID phiên đấu giá (tùy chọn).</param>
    /// <param name="keyword">Từ khóa tìm kiếm theo mã phiên, mã giao dịch, số SIM, tên người bán/mua (tùy chọn).</param>
    [HttpGet("admin/pending-reviews/by-auction")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<List<AuctionPendingTransferReviewGroupDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPendingReviewsGroupedByAuction(
        [FromQuery] Guid? auctionId = null,
        [FromQuery] string? keyword = null)
    {
        var result = await Mediator.Send(new GetPendingTransferReviewsGroupedByAuctionQuery(auctionId, keyword));
        return Ok(ApiResponse<List<AuctionPendingTransferReviewGroupDto>>.SuccessResult(result, "Lấy danh sách hồ sơ chờ duyệt gom nhóm theo phiên đấu giá thành công."));
    }

    /// <summary>
    /// [Admin / Consultant] Lấy hồ sơ bằng chứng chuyển nhượng chờ duyệt của một Phiên đấu giá cụ thể.
    /// </summary>
    /// <param name="auctionId">ID của phiên đấu giá.</param>
    [HttpGet("admin/auction/{auctionId:guid}/review")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<AuctionPendingTransferReviewGroupDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPendingReviewByAuction([FromRoute] Guid auctionId)
    {
        var result = await Mediator.Send(new GetPendingTransferReviewsGroupedByAuctionQuery(auctionId));
        if (result.Count == 0)
        {
            return NotFound(ApiResponse<object>.FailureResult($"Không tìm thấy hồ sơ bằng chứng chờ duyệt cho phiên đấu giá '{auctionId}'."));
        }

        return Ok(ApiResponse<AuctionPendingTransferReviewGroupDto>.SuccessResult(result[0], "Lấy hồ sơ bằng chứng của phiên đấu giá thành công."));
    }

    /// <summary>
    /// [Admin / Consultant] Duyệt hoặc từ chối trực tiếp một bộ bằng chứng (TransferProof) và toàn bộ ảnh con bên trong.
    /// Chỉ assignee hiện tại mới có quyền duyệt (ADMIN cũng phải nhận xử lý hoặc reassign về mình).
    /// </summary>
    /// <param name="transferProofId">ID của bộ bằng chứng cần duyệt/từ chối.</param>
    /// <param name="request">Thông tin phê duyệt (isApproved, rejectionReason, expectedVersion).</param>
    [HttpPost("admin/proofs/{transferProofId:guid}/review")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<SimTransferDetailsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReviewProof([FromRoute] Guid transferProofId, [FromBody] ReviewSimTransferProofRequest request)
    {
        var command = new ReviewSimTransferProofCommand(
            TransferProofId: transferProofId,
            AdminUserId: CurrentUserId,
            IsApproved: request.IsApproved,
            RejectionReason: request.RejectionReason,
            ExpectedVersion: request.ExpectedVersion,
            IsAdmin: IsAdmin,
            IsConsultant: IsConsultant
        );

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SimTransferDetailsDto>.SuccessResult(result, result.Message ?? "Đã xử lý duyệt bộ bằng chứng thành công."));
    }

    /* ═══════════════════════════════════════════════════════════════════════════
       HÀNG ĐỢI DUYỆT HỒ SƠ, KHÓA MỀM (SOFT LOCK), AUDIT & POLLING CONTRACT
       Prefix: /api/SimTransfers/admin/proof-reviews
       ═══════════════════════════════════════════════════════════════════════════ */

    /// <summary>
    /// [Admin / Consultant] Lấy hàng đợi hồ sơ chờ duyệt phân trang, lọc trực tiếp tại CSDL theo 4 view: UNASSIGNED (mặc định), MINE, OVERDUE, PRIORITY.
    /// Trả 200 OK kèm Cache-Control: private, no-store cho cơ chế polling.
    /// </summary>
    [HttpGet("admin/proof-reviews")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofQueueResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetProofReviewQueue(
        [FromQuery] string? view = "UNASSIGNED",
        [FromQuery] int pageIndex = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] Guid? auctionId = null,
        [FromQuery] string? keyword = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortOrder = null)
    {
        SetNoStorePollingHeaders();
        var result = await Mediator.Send(new GetTransferProofReviewQueueQuery(
            View: view,
            CurrentUserId: CurrentUserId,
            IsAdmin: IsAdmin,
            IsConsultant: IsConsultant,
            PageIndex: pageIndex,
            PageSize: pageSize,
            AuctionId: auctionId,
            Keyword: keyword,
            SortBy: sortBy,
            SortOrder: sortOrder));

        return Ok(ApiResponse<TransferProofQueueResponseDto>.SuccessResult(result, "Lấy hàng đợi duyệt hồ sơ thành công."));
    }

    /// <summary>
    /// [Admin / Consultant] Xem chi tiết hồ sơ (kể cả trạng thái terminal) cùng snapshot khóa mềm và trang đầu timeline.
    /// Thuần đọc: không ghi sự kiện OPENED và không tăng version.
    /// </summary>
    [HttpGet("admin/proof-reviews/{proofId:guid}")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofReviewDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProofReviewDetail(
        [FromRoute] Guid proofId,
        [FromQuery] int eventsPageIndex = 1,
        [FromQuery] int eventsPageSize = 20)
    {
        SetNoStorePollingHeaders();
        var result = await Mediator.Send(new GetTransferProofReviewDetailQuery(
            ProofId: proofId,
            CurrentUserId: CurrentUserId,
            IsAdmin: IsAdmin,
            IsConsultant: IsConsultant,
            EventsPageIndex: eventsPageIndex,
            EventsPageSize: eventsPageSize));

        return Ok(ApiResponse<TransferProofReviewDetailDto>.SuccessResult(result, "Lấy chi tiết hồ sơ duyệt thành công."));
    }

    /// <summary>
    /// [Admin / Consultant] Lấy timeline kiểm toán phân trang (sort xác định theo OccurredAtUtc, Id; pageSize tối đa 100).
    /// </summary>
    [HttpGet("admin/proof-reviews/{proofId:guid}/events")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofEventsResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProofReviewEvents(
        [FromRoute] Guid proofId,
        [FromQuery] int pageIndex = 1,
        [FromQuery] int pageSize = 20)
    {
        SetNoStorePollingHeaders();
        var result = await Mediator.Send(new GetTransferProofReviewEventsQuery(proofId, pageIndex, pageSize));
        return Ok(ApiResponse<TransferProofEventsResponseDto>.SuccessResult(result, "Lấy lịch sử xử lý hồ sơ thành công."));
    }

    /// <summary>
    /// [Admin / Consultant] Ghi nhận sự kiện OPENED (chống trùng theo openRequestId) và trả về chi tiết hồ sơ.
    /// Không tăng proof version hoặc UpdatedAt.
    /// </summary>
    [HttpPost("admin/proof-reviews/{proofId:guid}/open")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofReviewDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> OpenProofReview(
        [FromRoute] Guid proofId,
        [FromBody] OpenTransferProofReviewRequest request)
    {
        var result = await Mediator.Send(new OpenTransferProofReviewCommand(
            ProofId: proofId,
            ActorUserId: CurrentUserId,
            IsAdmin: IsAdmin,
            IsConsultant: IsConsultant,
            OpenRequestId: request.OpenRequestId));

        return Ok(ApiResponse<TransferProofReviewDetailDto>.SuccessResult(result, "Đã ghi nhận mở hồ sơ thành công."));
    }

    /// <summary>
    /// [Admin / Consultant] Nhận xử lý (claim / khóa mềm) một hồ sơ PENDING chưa có người nhận.
    /// </summary>
    [HttpPost("admin/proof-reviews/{proofId:guid}/claim")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofReviewStateDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ClaimProofReview(
        [FromRoute] Guid proofId,
        [FromBody] ClaimTransferProofRequest request)
    {
        var result = await Mediator.Send(new ClaimTransferProofCommand(
            ProofId: proofId,
            ActorUserId: CurrentUserId,
            IsAdmin: IsAdmin,
            IsConsultant: IsConsultant,
            ExpectedVersion: request.ExpectedVersion));

        return Ok(ApiResponse<TransferProofReviewStateDto>.SuccessResult(result, "Đã nhận xử lý hồ sơ thành công."));
    }

    /// <summary>
    /// [Admin] Chuyển hồ sơ đang được xử lý sang nhân viên khác (bắt buộc reason; reviewDueAt UTC tương lai tùy chọn).
    /// </summary>
    [HttpPost("admin/proof-reviews/{proofId:guid}/reassign")]
    [Authorize(Roles = "ADMIN,Admin")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofReviewStateDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReassignProofReview(
        [FromRoute] Guid proofId,
        [FromBody] ReassignTransferProofRequest request)
    {
        var result = await Mediator.Send(new ReassignTransferProofCommand(
            ProofId: proofId,
            ActorUserId: CurrentUserId,
            IsAdmin: IsAdmin,
            AssigneeUserId: request.AssigneeUserId,
            Reason: request.Reason,
            ReviewDueAt: request.ReviewDueAt,
            ExpectedVersion: request.ExpectedVersion));

        return Ok(ApiResponse<TransferProofReviewStateDto>.SuccessResult(result, "Đã chuyển người xử lý hồ sơ thành công."));
    }

    /// <summary>
    /// [Admin] Mở khóa (unassign) hồ sơ về hàng đợi chưa nhận xử lý (giữ nguyên cờ ưu tiên).
    /// </summary>
    [HttpPost("admin/proof-reviews/{proofId:guid}/unassign")]
    [Authorize(Roles = "ADMIN,Admin")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofReviewStateDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UnassignProofReview(
        [FromRoute] Guid proofId,
        [FromBody] UnassignTransferProofRequest request)
    {
        var result = await Mediator.Send(new UnassignTransferProofCommand(
            ProofId: proofId,
            ActorUserId: CurrentUserId,
            IsAdmin: IsAdmin,
            Reason: request.Reason,
            ExpectedVersion: request.ExpectedVersion));

        return Ok(ApiResponse<TransferProofReviewStateDto>.SuccessResult(result, "Đã mở khóa hồ sơ về hàng đợi thành công."));
    }

    /// <summary>
    /// [Admin] Bật/tắt cờ ưu tiên thủ công cho hồ sơ PENDING (bắt buộc reason; no-op không tăng version/event).
    /// </summary>
    [HttpPost("admin/proof-reviews/{proofId:guid}/priority")]
    [Authorize(Roles = "ADMIN,Admin")]
    [ProducesResponseType(typeof(ApiResponse<TransferProofReviewStateDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetProofReviewPriority(
        [FromRoute] Guid proofId,
        [FromBody] SetTransferProofPriorityRequest request)
    {
        var result = await Mediator.Send(new SetTransferProofPriorityCommand(
            ProofId: proofId,
            ActorUserId: CurrentUserId,
            IsAdmin: IsAdmin,
            IsPriority: request.IsPriority,
            Reason: request.Reason,
            ExpectedVersion: request.ExpectedVersion));

        return Ok(ApiResponse<TransferProofReviewStateDto>.SuccessResult(result, "Đã cập nhật mức ưu tiên hồ sơ thành công."));
    }

    private void SetNoStorePollingHeaders()
    {
        if (Response != null)
        {
            Response.Headers["Cache-Control"] = "private, no-store";
        }
    }

    /// <summary>
    /// [Bên Mua] Xác nhận đã nhận SIM có sóng, hoàn tất chuyển giao quyền sở hữu SIM và giải ngân tiền Escrow cho Người Bán.
    /// </summary>
    /// <param name="tradeId">ID của giao dịch chuyển nhượng SIM.</param>
    [HttpPost("{tradeId:guid}/confirm")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<SimTransferDetailsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConfirmTransfer([FromRoute] Guid tradeId)
    {
        var command = new ConfirmSimTransferCommand(
            TradeId: tradeId,
            UserId: CurrentUserId
        );

        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SimTransferDetailsDto>.SuccessResult(result, result.Message ?? "Xác nhận nhận SIM và giải ngân thành công."));
    }

    private string? ResolveIdempotencyKey(string? formKey)
    {
        if (!string.IsNullOrWhiteSpace(formKey))
        {
            return formKey.Trim();
        }

        var headers = HttpContext?.Request?.Headers;
        if (headers == null)
        {
            return null;
        }

        if (headers.TryGetValue("Idempotency-Key", out var headerKey) && !string.IsNullOrWhiteSpace(headerKey))
        {
            return headerKey.ToString().Trim();
        }

        if (headers.TryGetValue("X-Idempotency-Key", out var xHeaderKey) && !string.IsNullOrWhiteSpace(xHeaderKey))
        {
            return xHeaderKey.ToString().Trim();
        }

        return null;
    }
}
