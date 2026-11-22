namespace TrustSimBackend.Application.Common.Interfaces;

public sealed record SmartCaSignatureVerificationResult(
    bool IsValid,
    string? ErrorMessage = null,
    string? Algorithm = null,
    string? CertificateThumbprint = null);

/// <summary>
/// Dịch vụ xác minh mật mã chữ ký số VNPT SmartCA với chứng thư X.509 đã chọn và đúng mã băm SHA-256 của tài liệu.
/// </summary>
public interface ISmartCaSignatureVerifier
{
    SmartCaSignatureVerificationResult Verify(
        string signatureValueBase64,
        string expectedDataToBeSignedHex,
        string certificateDataBase64,
        string expectedSerialNumber,
        DateTime verificationTimeUtc);
}
