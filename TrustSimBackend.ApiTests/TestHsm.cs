using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.ApiTests;

/// <summary>Deterministic isolated HSM adapter with real P-256 signing/verification. Not a SoftHSM integration claim.</summary>
public sealed class TestHsm : ISoftHsmClient, IFinancialSigningService, IDisposable
{
    private readonly ConcurrentDictionary<string, ECDsa> keys = new();
    public bool FailRequests { get; set; }
    private ECDsa Key(string label)
    { if (FailRequests) throw new HttpRequestException("Injected test HSM failure"); return keys.GetOrAdd(label, _ => ECDsa.Create(ECCurve.NamedCurves.nistP256)); }
    public Task<HsmGenerateKeyResponse> GenerateKeyPairAsync(HsmGenerateKeyRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(new HsmGenerateKeyResponse(true, request.KeyLabel, request.KeyType, Key(request.KeyLabel).ExportSubjectPublicKeyInfoPem()));
    private static byte[] Hash(string? hex, string? data) => hex != null ? Convert.FromHexString(hex) : SHA256.HashData(Encoding.UTF8.GetBytes(data ?? ""));
    public Task<HsmSignResponse> SignAsync(HsmSignRequest request, CancellationToken cancellationToken = default)
    { var key = Key(request.KeyLabel); lock (key) return Task.FromResult(new HsmSignResponse(true, request.KeyLabel, Convert.ToBase64String(key.SignHash(Hash(request.DataHex, request.Data))))); }
    public Task<HsmVerifyResponse> VerifyAsync(HsmVerifyRequest request, CancellationToken cancellationToken = default)
    {
        var key = Key(request.KeyLabel); bool valid;
        try { lock (key) valid = key.VerifyHash(Hash(request.DataHex, request.Data), Convert.FromBase64String(request.SignatureBase64)); }
        catch (FormatException) { valid = false; }
        return Task.FromResult(new HsmVerifyResponse(valid, request.KeyLabel));
    }
    public Task<string> GetPublicKeyPemAsync(string keyLabel, CancellationToken cancellationToken = default) => Task.FromResult(Key(keyLabel).ExportSubjectPublicKeyInfoPem());
    public Task<HsmHealthResponse> CheckHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HsmHealthResponse("test-adapter", null, "isolated", 0, true, "P256", "1"));
    public Task<HsmEncryptResponse> EncryptAsync(HsmEncryptRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException("Not an RSA HSM integration fixture");
    public Task<HsmDecryptResponse> DecryptAsync(HsmDecryptRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException("Not an RSA HSM integration fixture");
    public Task<HsmBackupResponse> BackupAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Never back up isolated test keys");
    public Task<HsmBackupResponse> RestoreAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Never restore application keys");
    public async Task<string> SignHashAsync(string hashHex, CancellationToken cancellationToken = default) => (await SignAsync(new("financial", DataHex: hashHex, IsPrehashed: true), cancellationToken)).SignatureBase64;
    public async Task<bool> VerifySignatureAsync(string hashHex, string signatureBase64, CancellationToken cancellationToken = default) => (await VerifyAsync(new("financial", signatureBase64, DataHex: hashHex, IsPrehashed: true), cancellationToken)).Valid;
    public string GetPublicKeyPem() => Key("financial").ExportSubjectPublicKeyInfoPem();
    public void Dispose() { foreach (var key in keys.Values) key.Dispose(); keys.Clear(); }
}
