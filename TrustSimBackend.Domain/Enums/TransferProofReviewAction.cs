namespace TrustSimBackend.Domain.Enums;

/// <summary>
/// Các hành động kiểm toán vòng đời xử lý hồ sơ bằng chứng chuyển nhượng SIM (append-only).
/// </summary>
public enum TransferProofReviewAction
{
    OPENED = 0,
    CLAIMED = 1,
    REASSIGNED = 2,
    UNASSIGNED = 3,
    PRIORITY_CHANGED = 4,
    APPROVED = 5,
    REJECTED = 6,
    WITHDRAWN = 7
}
