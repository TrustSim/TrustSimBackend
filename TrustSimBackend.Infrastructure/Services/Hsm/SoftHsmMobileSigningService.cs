using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Infrastructure.Services.Hsm;

/// <summary>
/// Dịch vụ ký số người dùng tích hợp Universal SoftHSMv2 Microservice (hỗ trợ Hybrid Verification trong RAM).
/// </summary>
public sealed class SoftHsmMobileSigningService : IUserMobileSigningService
{
    private readonly ISoftHsmClient _hsmClient;
    private readonly SoftHsmSettings _settings;
    private readonly ILogger<SoftHsmMobileSigningService> _logger;

    public SoftHsmMobileSigningService(
        ISoftHsmClient hsmClient,
        IOptions<SoftHsmSettings> settings,
        ILogger<SoftHsmMobileSigningService> logger)
    {
        _hsmClient = hsmClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public string BuildKeyLabel(Guid userId, Guid profileId)
        => $"u:{userId.ToString("N")[..16]}:{profileId:N}";

    public async Task<(string KeyLabel, string PublicKeyPem)> CreateKeyPairAsync(
        Guid userId,
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        var keyLabel = BuildKeyLabel(userId, profileId);
        var req = new HsmGenerateKeyRequest(
            KeyLabel: keyLabel,
            KeyType: "ECDSA",
            Curve: "secp256r1");

        var res = await _hsmClient.GenerateKeyPairAsync(req, cancellationToken);
        _logger.LogInformation("[SoftHSM Mobile] Đã sinh cặp khóa ECDSA cho user {UserId} với nhãn '{KeyLabel}'.",
            userId, keyLabel);

        return (keyLabel, res.PublicKeyPem);
    }

    public async Task<string> SignDocumentHashAsync(
        string keyLabel,
        string sha256Hex,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyLabel))
        {
            throw new ArgumentException("KeyLabel không được để trống.", nameof(keyLabel));
        }

        if (string.IsNullOrWhiteSpace(sha256Hex))
        {
            throw new ArgumentException("SHA-256 hash không được để trống.", nameof(sha256Hex));
        }

        var signReq = new HsmSignRequest(
            KeyLabel: keyLabel,
            DataHex: sha256Hex.Trim().ToLowerInvariant(),
            IsPrehashed: true,
            Mechanism: "AUTO");

        var res = await _hsmClient.SignAsync(signReq, cancellationToken);
        return res.SignatureBase64;
    }

    public async Task<bool> VerifyUserSignatureAsync(
        string keyLabel,
        string sha256Hex,
        string signatureBase64,
        string? publicKeyPem,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sha256Hex) || string.IsNullOrWhiteSpace(signatureBase64))
        {
            return false;
        }

        // Hybrid Verification offline trong RAM bằng Public Key PEM
        if (_settings.UseHybridVerification && !string.IsNullOrWhiteSpace(publicKeyPem))
        {
            try
            {
                var hashBytes = Convert.FromHexString(sha256Hex.Trim());
                var sigBytes = Convert.FromBase64String(signatureBase64.Trim());

                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromPem(publicKeyPem);

                if (ecdsa.VerifyHash(hashBytes, sigBytes, DSASignatureFormat.IeeeP1363FixedFieldConcatenation) ||
                    ecdsa.VerifyHash(hashBytes, sigBytes, DSASignatureFormat.Rfc3279DerSequence))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SoftHSM Mobile] Xác minh offline thất bại cho key '{KeyLabel}', chuyển sang verify qua HSM.", keyLabel);
            }
        }

        if (string.IsNullOrWhiteSpace(keyLabel))
        {
            return false;
        }

        var verifyReq = new HsmVerifyRequest(
            KeyLabel: keyLabel,
            DataHex: sha256Hex.Trim().ToLowerInvariant(),
            SignatureBase64: signatureBase64.Trim(),
            IsPrehashed: true,
            Mechanism: "AUTO");

        var res = await _hsmClient.VerifyAsync(verifyReq, cancellationToken);
        return res.Valid;
    }
}
