using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TrustSimBackend.API.Controllers.Common;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Application.Features.Dispute.DTOs.Requests;
using TrustSimBackend.Domain.Filters;

namespace TrustSimBackend.API.Controllers;

[Authorize]
public class DisputesController(IDisputeWorkflow workflow, IDisputeSettlementService settlements) : BaseApiController
{
    private IActionResult Result<T>(T data, string message = "Thành công.")
    {
        Response.Headers.CacheControl = "private, no-store";
        return Ok(ApiResponse<T>.SuccessResult(data, message));
    }
    [HttpGet("eligibility")]
    public async Task<IActionResult> Eligibility(Guid tradeId, CancellationToken ct) => Result(await workflow.EligibilityAsync(tradeId, ct));
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] DisputeQueryFilter filter, CancellationToken ct) => Result(await workflow.ListAsync(filter, null, false, ct));
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Detail(Guid id, CancellationToken ct) => Result(await workflow.DetailAsync(id, false, ct));
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] DisputeCreateRequest request, CancellationToken ct) => Result(await workflow.CreateAsync(request, ct), "Đã tiếp nhận phản ánh.");
    [HttpPost("{id:guid}/resolve")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    public async Task<IActionResult> Resolve(Guid id, [FromBody] DisputeMutationRequest request, CancellationToken ct)
    {
        await workflow.MutateAsync(id, "resolve", request, ct);
        return Result(true, "Đã ghi kết luận. Việc xử lý giao dịch và tiền là bước riêng.");
    }
    [HttpGet("{id:guid}/events")]
    public async Task<IActionResult> Events(Guid id, int pageIndex = 1, int pageSize = 20, CancellationToken ct = default) => Result(await workflow.EventsAsync(id, false, pageIndex, pageSize, ct));
    [HttpPost("{id:guid}/proofs")]
    public async Task<IActionResult> Proofs(Guid id, [FromBody] DisputeMutationRequest request, CancellationToken ct) => Result(await workflow.MutateAsync(id, "proofs", request, ct));
    [HttpPost("evidence-uploads")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<IActionResult> Upload([FromForm] Guid tradeId, IFormFile file, CancellationToken ct) => Result(new { assetId = await workflow.UploadAsync(tradeId, file, ct) });
    [HttpGet("{id:guid}/proofs/{assetId:guid}/content")]
    public async Task<IActionResult> Content(Guid id, Guid assetId, CancellationToken ct)
    {
        var file = await workflow.ContentAsync(id, assetId, ct);
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Content, file.ContentType);
    }
    [HttpGet("admin/reviews")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    public async Task<IActionResult> Queue([FromQuery] DisputeQueryFilter filter, string? view = "UNASSIGNED", CancellationToken ct = default)
        => Result(await workflow.ListAsync(filter, view == "HISTORY" ? null : view, true, ct));
    [HttpGet("admin/reviews/{id:guid}")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    public async Task<IActionResult> StaffDetail(Guid id, CancellationToken ct) => Result(await workflow.DetailAsync(id, true, ct));
    [HttpGet("admin/reviews/{id:guid}/events")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    public async Task<IActionResult> StaffEvents(Guid id, int pageIndex = 1, int pageSize = 20, CancellationToken ct = default) => Result(await workflow.EventsAsync(id, true, pageIndex, pageSize, ct));
    [HttpGet("admin/trades/{tradeId:guid}/active-hold")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    public async Task<IActionResult> ActiveHold(Guid tradeId, CancellationToken ct)
        => Result(new { ticketId = await workflow.FindActiveHoldTicketAsync(tradeId, ct) });

    [HttpPost("admin/reviews/{id:guid}/{operation:regex(^(claim|reassign|unassign|priority|notes|request-evidence)$)}")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    public async Task<IActionResult> Change(Guid id, string operation, [FromBody] DisputeMutationRequest request, CancellationToken ct) => Result(await workflow.MutateAsync(id, operation, request, ct));
    public record OpenRequest(Guid OpenRequestId);
    [HttpPost("admin/reviews/{id:guid}/open")]
    [Authorize(Roles = "ADMIN,Admin,CONSULTANT,Consultant")]
    public async Task<IActionResult> Open(Guid id, [FromBody] OpenRequest request, CancellationToken ct) => Result(await workflow.MutateAsync(id, "open", new(null, RequestId: request.OpenRequestId), ct));
    [HttpGet("admin/holds")]
    [Authorize(Roles = "ADMIN,Admin")]
    public async Task<IActionResult> Holds(int pageIndex = 1, int pageSize = 20, CancellationToken ct = default) => Result(await workflow.HoldsAsync(pageIndex, pageSize, ct));
    [HttpPost("admin/holds/{id:guid}/resume")]
    [Authorize(Roles = "ADMIN,Admin")]
    public async Task<IActionResult> Resume(Guid id, [FromBody] DisputeMutationRequest request, CancellationToken ct) => Result(await workflow.ResumeAsync(id, request, ct));
    [HttpGet("admin/reviews/{id:guid}/settlement")]
    [Authorize(Roles = "ADMIN,Admin")]
    [ProducesResponseType(typeof(ApiResponse<DisputeSettlementPreviewDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SettlementPreview(Guid id, CancellationToken ct) => Result(await settlements.PreviewAsync(id, ct));
    [HttpPost("admin/reviews/{id:guid}/settlement")]
    [Authorize(Roles = "ADMIN,Admin")]
    [ProducesResponseType(typeof(ApiResponse<DisputeViewDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Settle(Guid id, [FromBody] DisputeSettlementRequest request, CancellationToken ct)
        => Result(await settlements.SettleAsync(id, request, ct), "Đã xử lý ký quỹ vào ví TrustSim. Thông báo cho hai bên đang được gửi.");
    [HttpGet("export")]
    [Authorize(Roles = "ADMIN,Admin")]
    public async Task<IActionResult> Export([FromQuery] DisputeQueryFilter filter)
    {
        var bytes = await Mediator.Send(new AdminExportDisputesQuery(filter));
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Disputes.xlsx");
    }
}
