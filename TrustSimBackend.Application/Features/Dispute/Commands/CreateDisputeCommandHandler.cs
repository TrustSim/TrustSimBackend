using MediatR;
using TrustSimBackend.Application.Features.Dispute.DTOs.Requests;
using TrustSimBackend.Application.Features.Dispute.DTOs.Responses;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Application.Features.Dispute.Commands;

public class CreateDisputeCommandHandler(IDisputeWorkflow workflow) : IRequestHandler<CreateDisputeCommand, DisputeTicketDto>
{
    public async Task<DisputeTicketDto> Handle(CreateDisputeCommand r, CancellationToken ct) => LegacyDisputeMapping.Map(await workflow.CreateAsync(new(r.TradeTransactionId, r.Reason, r.Category, r.CreateRequestId, r.AssetIds), ct));
}
