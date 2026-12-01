using TrustSimBackend.Domain.Base;

namespace TrustSimBackend.Domain.Entities.Dispute;

public class DisputeEvent : BaseEntity
{
    public Guid TicketId { get; set; }
    public Guid ActorUserId { get; set; }
    public string ActorDisplayName { get; set; } = "";
    public string Action { get; set; } = "";
    public bool IsInternal { get; set; }
    public string? Reason { get; set; }
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public Guid? FromAssigneeId { get; set; }
    public Guid? ToAssigneeId { get; set; }
    public DateTime? OldReviewDueAt { get; set; }
    public DateTime? NewReviewDueAt { get; set; }
    public Guid? RequestId { get; set; }
    public long TicketVersion { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

// Private evidence bytes never have a public storage URL. Temporary assets expire after 24h.
public class DisputeAsset : BaseEntity
{
    public Guid TradeId { get; set; }
    public Guid UploadedByUserId { get; set; }
    public Guid? TicketId { get; set; }
    public byte[] Content { get; set; } = [];
    public string ContentType { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? Description { get; set; }
    public DateTime UploadedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
}

public class TradeDisputeHold : BaseEntity
{
    public Guid TradeId { get; set; }
    public Guid TicketId { get; set; }
    public long Version { get; set; } = 1;
    public DateTime HeldAtUtc { get; set; }
    public DateTime? ReleasedAtUtc { get; set; }
    public Guid? ReleasedByUserId { get; set; }
    public string? ReleaseReason { get; set; }
    public double? TransferSecondsRemaining { get; set; }
    public double? LiquidationSecondsRemaining { get; set; }
}

public class DisputeOutboxMessage : BaseEntity
{
    public Guid TicketId { get; set; }
    public string Action { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime AvailableAtUtc { get; set; }
    public DateTime? ProcessedAtUtc { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public Guid? LeaseToken { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public bool ManualRecoveryRequired { get; set; }
}
