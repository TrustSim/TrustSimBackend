using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TrustSimBackend.API.Controllers.Common;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Domain.Filters;

namespace TrustSimBackend.API.Controllers;

[Route("api/ai/valuation")]
public class AiValuationController : BaseApiController
{
    private readonly ISimValuationJobCoordinator _jobCoordinator;

    public AiValuationController(ISimValuationJobCoordinator jobCoordinator)
    {
        _jobCoordinator = jobCoordinator;
    }

    /// <summary>
    /// Thực hiện thẩm định &amp; định giá SIM đồng bộ (giữ nguyên tương thích ngược)
    /// </summary>
    [HttpPost("estimate")]
    [ProducesResponseType(typeof(ApiResponse<SimValuationResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> EstimatePrice([FromBody] EvaluateSimPriceRequest request)
    {
        var command = new EvaluateSimPriceCommand(request.SimNumberId, request.PhoneNumber, CurrentUserId != Guid.Empty ? CurrentUserId : null);
        var result = await Mediator.Send(command);
        return Ok(ApiResponse<SimValuationResponseDto>.SuccessResult(result, "Định giá SIM bằng trí tuệ nhân tạo thành công."));
    }

    /// <summary>
    /// Thực hiện thẩm định &amp; định giá SIM theo luồng Server-Sent Events (SSE) thời gian thực 5 giai đoạn.
    /// Nếu người dùng rời trang giữa chừng, tác vụ vẫn hoàn tất ở nền và gửi thông báo để quay lại xem.
    /// </summary>
    [HttpPost("estimate/stream")]
    public async Task EstimatePriceStream([FromBody] EvaluateSimPriceRequest request, CancellationToken cancellationToken)
    {
        var currentUserId = CurrentUserId != Guid.Empty ? CurrentUserId : (Guid?)null;
        var job = await _jobCoordinator.StartJobAsync(request.SimNumberId, request.PhoneNumber, currentUserId, cancellationToken);
        await WriteSseStreamAsync(job.JobId, cancellationToken);
    }

    /// <summary>
    /// Khởi tạo tác vụ định giá SIM chạy nền (202 Accepted), trả về JobId để theo dõi hoặc nhận thông báo khi hoàn tất.
    /// </summary>
    [HttpPost("estimate/async")]
    [ProducesResponseType(typeof(ApiResponse<StartAsyncValuationResponseDto>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> StartEstimateAsync([FromBody] EvaluateSimPriceRequest request, CancellationToken cancellationToken)
    {
        var currentUserId = CurrentUserId != Guid.Empty ? CurrentUserId : (Guid?)null;
        var job = await _jobCoordinator.StartJobAsync(request.SimNumberId, request.PhoneNumber, currentUserId, cancellationToken);
        var dto = new StartAsyncValuationResponseDto
        {
            JobId = job.JobId,
            Status = job.Status,
            StreamUrl = $"/api/ai/valuation/jobs/{job.JobId}/stream",
            ResultUrl = $"/api/ai/valuation/jobs/{job.JobId}"
        };
        return Accepted(ApiResponse<StartAsyncValuationResponseDto>.SuccessResult(dto, "Đã tiếp nhận yêu cầu định giá SIM chạy nền."));
    }

    /// <summary>
    /// Kết nối SSE stream theo dõi tiến trình của một tác vụ định giá đã khởi tạo.
    /// </summary>
    [HttpGet("jobs/{jobId:guid}/stream")]
    public async Task StreamValuationJob([FromRoute] Guid jobId, CancellationToken cancellationToken)
    {
        var currentUserId = CurrentUserId != Guid.Empty ? CurrentUserId : (Guid?)null;
        await _jobCoordinator.EnsureJobAccessAsync(jobId, currentUserId, IsAdmin, cancellationToken);
        await WriteSseStreamAsync(jobId, cancellationToken);
    }

    /// <summary>
    /// Tra cứu trạng thái và kết quả chi tiết của tác vụ định giá khi người dùng quay lại từ thông báo.
    /// </summary>
    [HttpGet("jobs/{jobId:guid}")]
    [ProducesResponseType(typeof(ApiResponse<SimValuationJobStatusDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetValuationJobStatus([FromRoute] Guid jobId, CancellationToken cancellationToken)
    {
        var currentUserId = CurrentUserId != Guid.Empty ? CurrentUserId : (Guid?)null;
        await _jobCoordinator.EnsureJobAccessAsync(jobId, currentUserId, IsAdmin, cancellationToken);

        var status = await _jobCoordinator.GetJobStatusAsync(jobId, cancellationToken);
        if (status == null)
        {
            return NotFound(ApiResponse<object>.FailureResult($"Không tìm thấy phiên định giá SIM với mã {jobId} hoặc phiên đã hết hạn."));
        }

        return Ok(ApiResponse<SimValuationJobStatusDto>.SuccessResult(status, "Lấy trạng thái định giá SIM thành công."));
    }

    private async Task WriteSseStreamAsync(Guid jobId, CancellationToken cancellationToken)
    {
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.Append("Cache-Control", "no-cache");
        Response.Headers.Append("Connection", "keep-alive");
        Response.Headers.Append("X-Accel-Buffering", "no");

        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        try
        {
            await foreach (var ev in _jobCoordinator.StreamJobEventsAsync(jobId, cancellationToken))
            {
                var payloadJson = JsonSerializer.Serialize(ev, jsonOptions);
                await Response.WriteAsync($"event: {ev.EventType}\ndata: {payloadJson}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Client ngắt kết nối SSE giữa chừng: tác vụ nền vẫn chạy tiếp và sẽ gửi thông báo khi hoàn tất.
        }
    }

    /// <summary>
    /// Áp dụng mức giá do AI định giá trực tiếp vào số SIM
    /// </summary>
    [HttpPost("apply/{valuationId:guid}")]
    [Authorize]
    [ProducesResponseType(typeof(ApiResponse<bool>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApplyValuationPrice([FromRoute] Guid valuationId)
    {
        var command = new ApplyValuationPriceCommand(valuationId, CurrentUserId, IsAdmin);
        var result = await Mediator.Send(command);
        return Ok(ApiResponse<bool>.SuccessResult(result, "Đã áp dụng mức giá định giá vào số SIM thành công."));
    }

    /// <summary>
    /// Lấy lịch sử tất cả các lần định giá của một số SIM (lọc theo model AI, trạng thái áp dụng, phân trang)
    /// </summary>
    [HttpGet("sim/{simNumberId:guid}/history")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<SimValuationResponseDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetValuationHistory([FromRoute] Guid simNumberId, [FromQuery] SimValuationQueryFilter filter)
    {
        var result = await Mediator.Send(new GetSimValuationHistoryQuery(simNumberId, filter));
        return HandlePagedResult(result, "Lấy lịch sử định giá SIM thành công.");
    }
}
