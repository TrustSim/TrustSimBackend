using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TrustSimBackend.API.Controllers.Common;
using TrustSimBackend.Application.Features.Auction.Alerts;

namespace TrustSimBackend.API.Controllers;

[Authorize]
public class AuctionAlertsController(IAuctionAlertService service) : BaseApiController
{
    [HttpGet("maintenance"), Authorize(Roles = "ADMIN")]
    public async Task<IActionResult> Maintenance(CancellationToken ct) => HandleResult(await service.OperationsAsync(ct));

    [HttpPost("maintenance/{id:guid}/retry"), Authorize(Roles = "ADMIN")]
    public async Task<IActionResult> Retry(Guid id, [FromQuery] bool delivery, CancellationToken ct)
    {
        await service.RetryAsync(id, delivery, ct); return HandleResult(true);
    }
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => HandleResult(await service.ListAsync(CurrentUserId, ct));

    [HttpPost]
    public async Task<IActionResult> Create(AuctionAlertInput input, CancellationToken ct)
        => HandleResult(await service.SaveAsync(CurrentUserId, null, input, ct));

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, AuctionAlertInput input, CancellationToken ct)
        => HandleResult(await service.SaveAsync(CurrentUserId, id, input, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] long expectedVersion, CancellationToken ct)
    {
        await service.DeleteAsync(CurrentUserId, id, expectedVersion, ct);
        return HandleResult(true);
    }
}
