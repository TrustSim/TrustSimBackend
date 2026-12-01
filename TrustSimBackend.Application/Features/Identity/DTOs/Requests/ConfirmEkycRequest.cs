namespace TrustSimBackend.Application.Features.Identity.DTOs.Requests;

/// <summary>
/// Dữ liệu người dùng xác nhận sau khi xem lại; chưa phải thông tin định danh đã xác minh.
/// </summary>
public class ConfirmEkycRequest
{
    /// <summary>Khóa định danh (VerificationId) của hồ sơ eKYC từ kết quả phân tích AI Pha 1.</summary>
    public Guid VerificationId { get; set; }
    public Guid ExpectedVersion { get; set; }
    public EkycReviewedData? ReviewedData { get; set; }
    public bool Accepted { get; set; }
}
