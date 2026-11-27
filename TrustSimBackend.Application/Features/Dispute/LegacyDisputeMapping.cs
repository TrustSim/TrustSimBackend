using TrustSimBackend.Application.Features.Dispute.DTOs.Responses;
using TrustSimBackend.Domain.Enums;
namespace TrustSimBackend.Application.Features.Dispute;
internal static class LegacyDisputeMapping
{
    public static DisputeTicketDto Map(DisputeViewDto d) => new() { Id = d.Id, TradeTransactionId = d.TradeTransactionId,
        ComplainantId = d.ComplainantId, Reason = d.Reason, Status = Enum.Parse<DisputeStatus>(d.Status),
        AdminResolutionNotes = d.AdminResolutionNotes, CreatedDate = d.CreatedDate };
}
