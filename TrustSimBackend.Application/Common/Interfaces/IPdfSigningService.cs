namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Kết quả niêm phong số PAdES X.509 trên file PDF.
/// </summary>
public record PadesSignResult(
    byte[] SignedPdfBytes,
    string Sha256Hash,
    string CertificateSerial,
    DateTime SignedAt,
    DateTime? TsaTimestamp,
    string? TsaAuthority);

/// <summary>
/// Kết quả xác minh mật mã chữ ký số PAdES nhúng trong tệp PDF phía máy chủ.
/// </summary>
public record PadesVerificationResult(
    bool IsValid,
    string? CertificateSerial,
    string? SignatureReason,
    int SignatureCount,
    string? ErrorMessage,
    string? BoundRawDocumentHash = null);

/// <summary>
/// Interface dịch vụ ký số PAdES niêm phong hợp đồng số bằng Chứng thư số Sàn và RFC 3161 TSA.
/// </summary>
public interface IPdfSigningService
{
    /// <summary>
    /// Ký số PAdES-B-LTA Detached Signature lên tài liệu PDF, tích hợp dấu thời gian RFC 3161.
    /// </summary>
    Task<PadesSignResult> SignPdfPadesAsync(
        byte[] sourcePdfBytes,
        string signatureReason,
        string signatureLocation,
        IReadOnlyList<SignatureStampBoxDto> stampBoxes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Xác minh mật mã chữ ký số PAdES nhúng trong tệp PDF (toàn vẹn tài liệu, phạm vi phủ toàn bộ PDF,
    /// serial chứng thư nếu có và đối chiếu mã băm tài liệu gốc ràng buộc trong siêu dữ liệu đã ký nếu có).
    /// </summary>
    Task<PadesVerificationResult> VerifyPdfPadesAsync(
        byte[] pdfBytes,
        string? expectedCertificateSerial = null,
        string? expectedRawDocumentHash = null,
        CancellationToken cancellationToken = default);
}
