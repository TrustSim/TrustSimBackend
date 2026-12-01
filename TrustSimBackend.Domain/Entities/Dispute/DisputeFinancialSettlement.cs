using TrustSimBackend.Domain.Base;

namespace TrustSimBackend.Domain.Entities.Dispute;

// One immutable escrow disposition per ticket/escrow. Bank withdrawal is a separate workflow.
public class DisputeFinancialSettlement : BaseEntity
{
    public Guid TicketId { get; set; }
    public Guid TradeId { get; set; }
    public Guid EscrowId { get; set; }
    public Guid ActorUserId { get; set; }
    public Guid RequestId { get; set; }
    public string RequestHash { get; set; } = "";
    public string Action { get; set; } = "";
    public string Reason { get; set; } = "";
    public Guid RecipientUserId { get; set; }
    public Guid RecipientWalletId { get; set; }
    public decimal EscrowAmount { get; set; }
    public decimal PlatformFeeAmount { get; set; }
    public decimal RecipientAmount { get; set; }
    public Guid LedgerJournalId { get; set; }
    public string JournalCode { get; set; } = "";
    public DateTime SettledAtUtc { get; set; }
    public bool TransferCompletedConfirmed { get; set; }
    public bool TransferNotCompletedConfirmed { get; set; }
}
