using TrustSimBackend.Domain.Base;

namespace TrustSimBackend.Domain.Entities.Trade;

/// <summary>
/// Bản ghi durable outbox trong cùng DB transaction với transition duyệt/rút/hoàn tất bằng chứng,
/// bảo đảm các tác vụ ngoài DB (notification, hủy delay job, niêm phong biên bản thanh lý) được thực thi idempotent sau commit.
/// </summary>
public class TransferProofOutboxMessage : BaseEntity
{
    public string DeduplicationKey { get; set; } = string.Empty;
    public string MessageType { get; set; } = string.Empty;
    public Guid TradeId { get; set; }
    public Guid? TransferProofId { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public string Status { get; set; } = "PENDING";
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public string? LockedBy { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessedAtUtc { get; set; }
}
