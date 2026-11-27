using MediatR;
using TrustSimBackend.Application.Features.Dispute.DTOs.Requests;
using TrustSimBackend.Application.Features.Dispute.DTOs.Responses;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Application.Features.Dispute.Queries;

public class GetDisputeByIdQueryHandler(IDisputeWorkflow workflow) : IRequestHandler<GetDisputeByIdQuery, DisputeTicketDto>
{
    public async Task<DisputeTicketDto> Handle(GetDisputeByIdQuery r, CancellationToken ct) => LegacyDisputeMapping.Map(await workflow.DetailAsync(r.Id, false, ct));
}
