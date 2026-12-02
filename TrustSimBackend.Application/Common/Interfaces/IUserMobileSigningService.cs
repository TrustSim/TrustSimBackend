namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Dịch vụ ký số người dùng trên SoftHSMv2 (thay thế VNPT SmartCA, không cần CCCD/SĐT).
/// </summary>
public interface IUserMobileSigningService
{
    string BuildKeyLabel(Guid userId, Guid profileId);

    Task<(string KeyLabel, string PublicKeyPem)> CreateKeyPairAsync(
        Guid userId,
        Guid profileId,
        CancellationToken cancellationToken = default);

    Task<string> SignDocumentHashAsync(
        string keyLabel,
        string sha256Hex,
        CancellationToken cancellationToken = default);

    Task<bool> VerifyUserSignatureAsync(
        string keyLabel,
        string sha256Hex,
        string signatureBase64,
        string? publicKeyPem,
        CancellationToken cancellationToken = default);
}
