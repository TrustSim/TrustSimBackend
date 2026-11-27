using MediatR;
using TrustSimBackend.Application.Features.Dispute.DTOs.Responses;

namespace TrustSimBackend.Application.Features.Dispute.DTOs.Requests;

public record CreateDisputeCommand(
    Guid TradeTransactionId,
    string Reason,
    Guid ComplainantId = default,
    string Category = "OTHER", Guid? CreateRequestId = null, List<Guid>? AssetIds = null
) : IRequest<DisputeTicketDto>;
