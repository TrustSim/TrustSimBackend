using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.ApiTests;

/// <summary>Legacy provider pending-only adapter; it never simulates an approved signature.</summary>
public sealed class TestSmartCa : ISmartCaService, IDisposable
{
    private readonly RSA key = RSA.Create(2048);
    private readonly ConcurrentDictionary<string, string> transactions = new();
    public Task<IReadOnlyList<SmartCaCertificateDto>> GetUserCertificatesAsync(string citizenIdOrTaxCode, string? serialNumber = null, CancellationToken cancellationToken = default)
    {
        var request = new CertificateRequest("CN=Test buyer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return Task.FromResult<IReadOnlyList<SmartCaCertificateDto>>([new("TEST-CERT", cert.SerialNumber, "REMOTE", "ISOLATED TEST", "ACTIVE", "CN=Test buyer", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(30), Convert.ToBase64String(cert.RawData), null, null)]);
    }
    public Task<SmartCaSignInitiatedResultDto> InitiateSignHashAsync(SmartCaSignHashRequestDto request, CancellationToken cancellationToken = default)
    { var code = "TEST-" + Guid.NewGuid().ToString("N"); transactions[code] = request.TransactionId; return Task.FromResult(new SmartCaSignInitiatedResultDto(true, 0, "Pending test approval", request.TransactionId, code, ExpiredIn: 300)); }
    public Task<SmartCaSignStatusResultDto> GetSignTransactionStatusAsync(string tranCode, CancellationToken cancellationToken = default)
        => Task.FromResult(new SmartCaSignStatusResultDto(false, 0, "Pending test approval", transactions.GetValueOrDefault(tranCode, tranCode), []));
    public Task<SmartCaSignStatusResultDto> ConfirmIntegratedSignAsync(string citizenIdOrTaxCode, string userPassword, string transactionId, string sad, CancellationToken cancellationToken = default)
        => Task.FromResult(new SmartCaSignStatusResultDto(false, 0, "Pending test approval", transactionId, []));
    public void Dispose() => key.Dispose();
}
