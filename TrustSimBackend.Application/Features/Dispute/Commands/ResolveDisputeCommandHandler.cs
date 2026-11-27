using MediatR;
using TrustSimBackend.Application.Features.Dispute.DTOs.Requests;
using TrustSimBackend.Application.Features.Dispute.DTOs.Responses;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Application.Features.Dispute.Commands;

public class ResolveDisputeCommandHandler(IDisputeWorkflow workflow) : IRequestHandler<ResolveDisputeCommand, bool>
{
    public async Task<bool> Handle(ResolveDisputeCommand r, CancellationToken ct)
    {
        await workflow.MutateAsync(r.TicketId, "resolve", new(r.ExpectedVersion, ResolutionStatus: r.ResolutionStatus.ToString(), ResolutionNotes: r.ResolutionNotes), ct);
        return true;
    }
}
