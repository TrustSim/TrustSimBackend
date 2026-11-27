namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình SLA và chính sách khóa mềm / optimistic concurrency cho hàng đợi duyệt hồ sơ chuyển nhượng SIM.
/// </summary>
public class TransferProofReviewSettings
{
    public const string SectionName = "TransferProofReview";

    /// <summary>
    /// Thời hạn SLA xử lý hồ sơ tính bằng giờ liên tục kể từ khi nhận xử lý (bắt buộc > 0).
    /// </summary>
    public int SlaHours { get; set; } = 24;

    /// <summary>
    /// Bật chế độ bắt buộc expectedVersion và assignee guard cho review/withdraw.
    /// </summary>
    public bool EnforceStrictVersionAndAssignment { get; set; } = true;

    public int GetValidatedSlaHours()
    {
        if (SlaHours <= 0)
        {
            throw new InvalidOperationException($"Cấu hình {SectionName}:SlaHours phải lớn hơn 0 (giá trị hiện tại: {SlaHours}).");
        }

        return SlaHours;
    }
}
