using MediatR;
using TrustSimBackend.Application.Features.Dispute.DTOs.Requests;
using TrustSimBackend.Application.Features.Dispute.DTOs.Responses;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Application.Features.Dispute.Queries;

public class GetDisputesQueryHandler(IDisputeWorkflow workflow) : IRequestHandler<GetDisputesQuery, PagedResult<DisputeTicketDto>>
{
    public async Task<PagedResult<DisputeTicketDto>> Handle(GetDisputesQuery r, CancellationToken ct)
    {
        var result = await workflow.ListAsync(r.Filter, null, false, ct);
        return new(result.Items.Select(LegacyDisputeMapping.Map).ToList(), result.TotalCount, result.PageIndex, result.PageSize);
    }
}
