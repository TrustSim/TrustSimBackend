using TrustSimBackend.Domain.Base;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Domain.Entities.Trade;

/// <summary>
/// Nhật ký sự kiện kiểm toán append-only cho vòng đời tiếp nhận, khóa mềm và duyệt bộ bằng chứng chuyển nhượng SIM.
/// </summary>
public class TransferProofReviewEvent : BaseEntity
{
    public Guid TransferProofId { get; set; }
    public virtual TransferProof? TransferProof { get; set; }

    public Guid ActorUserId { get; set; }
    public virtual UserAccount? ActorUser { get; set; }

    /// <summary>
    /// Tên hiển thị của người thao tác tại thời điểm xảy ra sự kiện (snapshot lịch sử).
    /// </summary>
    public string ActorDisplayNameSnapshot { get; set; } = string.Empty;

    public TransferProofReviewAction Action { get; set; }

    public string? Reason { get; set; }

    public ProofStatus? FromStatus { get; set; }
    public ProofStatus? ToStatus { get; set; }

    public Guid? FromAssigneeUserId { get; set; }
    public Guid? ToAssigneeUserId { get; set; }

    public DateTime? OldReviewDueAt { get; set; }
    public DateTime? NewReviewDueAt { get; set; }

    public long ProofVersion { get; set; }

    /// <summary>
    /// Khóa chống trùng riêng cho hành động OPENED (unique theo TransferProofId + ActorUserId + OpenRequestId).
    /// </summary>
    public Guid? OpenRequestId { get; set; }

    /// <summary>
    /// Siêu dữ liệu bổ sung có kiểm soát (không chứa ảnh, token, chứng thư hay payload thô).
    /// </summary>
    public string? MetadataJson { get; set; }

    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
}
