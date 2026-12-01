namespace TrustSimBackend.Application.Features.Dispute;

public record DisputeSettlementRequest(long? ExpectedVersion, long? ExpectedHoldVersion,
    Guid RequestId, string Action, string Reason, bool TransferCompletedConfirmed = false,
    bool TransferNotCompletedConfirmed = false);

public record DisputeSettlementDto(Guid Id, string Status, string Action, decimal EscrowAmount,
    decimal PlatformFeeAmount, decimal RecipientAmount, Guid RecipientUserId, string Currency,
    DateTime SettledAtUtc, string Reason);

public record DisputeResolutionDto(bool IsResolved, string Outcome, string? Summary,
    DateTime? ResolvedAt, string FinancialStatus, DisputeSettlementDto? Settlement);

public record DisputeSettlementPreviewDto(Guid TicketId, long ExpectedVersion, Guid? HoldId,
    long? ExpectedHoldVersion, bool CanSettle, string? BlockedReason, string? AllowedAction,
    decimal EscrowAmount, decimal PlatformFeeAmount, decimal RecipientAmount, Guid? RecipientUserId,
    string Currency, string CreditDestination, DisputeSettlementDto? ExistingSettlement);

public interface IDisputeSettlementService
{
    Task<DisputeSettlementPreviewDto> PreviewAsync(Guid ticketId, CancellationToken ct);
    Task<DisputeViewDto> SettleAsync(Guid ticketId, DisputeSettlementRequest request, CancellationToken ct);
}
