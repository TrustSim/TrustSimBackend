using System.Text.Json;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Kho lưu trữ phiên ký VNPT SmartCA và bản chụp PDF hợp đồng dùng chung có thời hạn dựa trên Redis.
/// Không dùng file cục bộ để tránh lệch dữ liệu giữa các instance; từ chối thao tác (fail-closed) khi Redis không khả dụng.
/// </summary>
public class RedisSmartCaSessionStore : ISmartCaSessionStore
{
    private const string TranKeyPrefix = "smartca:session:tran:";
    private const string TxKeyPrefix = "smartca:session:tx:";
    private const string UserKeyPrefix = "smartca:session:user:";
    private const string SnapshotKeyPrefix = "smartca:contract:pdf:";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IConnectionMultiplexer? _redis;
    private readonly ILogger<RedisSmartCaSessionStore> _logger;
    private readonly Func<DateTime> _utcNow;

    public RedisSmartCaSessionStore(
        ILogger<RedisSmartCaSessionStore> logger,
        IConnectionMultiplexer? redis = null,
        Func<DateTime>? utcNow = null)
    {
        _logger = logger;
        _redis = redis;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task SaveAsync(
        SmartCaPendingContractSession session,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        var db = GetRequiredDatabase();
        var effectiveTtl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromMinutes(5);
        var payload = JsonSerializer.Serialize(session, JsonOptions);

        if (!string.IsNullOrWhiteSpace(session.TranCode))
        {
            await db.StringSetAsync(BuildTranKey(session.TranCode), payload, effectiveTtl, keepTtl: false, when: When.Always);
        }

        if (!string.IsNullOrWhiteSpace(session.TransactionId))
        {
            await db.StringSetAsync(BuildTxKey(session.TransactionId), payload, effectiveTtl, keepTtl: false, when: When.Always);
        }

        if (session.TradeId != Guid.Empty && session.UserId != Guid.Empty && !string.IsNullOrWhiteSpace(session.TranCode))
        {
            await db.StringSetAsync(BuildUserKey(session.TradeId, session.UserId), session.TranCode.Trim(), effectiveTtl, keepTtl: false, when: When.Always);
        }
    }

    public async Task<SmartCaPendingContractSession?> GetAsync(
        string tranCodeOrTransactionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tranCodeOrTransactionId))
        {
            return null;
        }

        var db = GetRequiredDatabase();
        var key = tranCodeOrTransactionId.Trim();

        var value = await db.StringGetAsync(BuildTranKey(key));
        if (!value.HasValue)
        {
            value = await db.StringGetAsync(BuildTxKey(key));
        }

        if (!value.HasValue)
        {
            return null;
        }

        return await DeserializeAndValidateSessionAsync(value.ToString(), key, cancellationToken);
    }

    public async Task<SmartCaPendingContractSession?> GetLatestForUserAsync(
        Guid tradeId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (tradeId == Guid.Empty || userId == Guid.Empty)
        {
            return null;
        }

        var db = GetRequiredDatabase();
        var tranCodeValue = await db.StringGetAsync(BuildUserKey(tradeId, userId));
        if (!tranCodeValue.HasValue)
        {
            return null;
        }

        var session = await GetAsync(tranCodeValue.ToString(), cancellationToken);
        if (session == null || session.TradeId != tradeId || session.UserId != userId)
        {
            return null;
        }

        return session;
    }

    public async Task RemoveAsync(
        SmartCaPendingContractSession session,
        CancellationToken cancellationToken = default)
    {
        var db = GetRequiredDatabase();

        if (!string.IsNullOrWhiteSpace(session.TranCode))
        {
            await db.KeyDeleteAsync(BuildTranKey(session.TranCode));
        }

        if (!string.IsNullOrWhiteSpace(session.TransactionId))
        {
            await db.KeyDeleteAsync(BuildTxKey(session.TransactionId));
        }

        if (session.TradeId != Guid.Empty && session.UserId != Guid.Empty)
        {
            await db.KeyDeleteAsync(BuildUserKey(session.TradeId, session.UserId));
        }
    }

    public async Task SaveContractSnapshotAsync(
        SmartCaContractPdfSnapshot snapshot,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        var db = GetRequiredDatabase();
        var effectiveTtl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromHours(48);
        var payload = SerializeSnapshot(snapshot);
        await db.StringSetAsync(BuildSnapshotKey(snapshot.TradeId), payload, effectiveTtl, keepTtl: false, when: When.Always);
    }

    public async Task<SmartCaContractPdfSnapshot> GetOrCreateContractSnapshotAsync(
        SmartCaContractPdfSnapshot candidateSnapshot,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        var db = GetRequiredDatabase();
        var effectiveTtl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromHours(48);
        var key = BuildSnapshotKey(candidateSnapshot.TradeId);
        var payload = SerializeSnapshot(candidateSnapshot);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var created = await db.StringSetAsync(key, payload, effectiveTtl, keepTtl: false, when: When.NotExists);
            if (created)
            {
                return candidateSnapshot;
            }

            var existing = await GetContractSnapshotAsync(candidateSnapshot.TradeId, cancellationToken);
            if (existing != null)
            {
                return existing;
            }
        }

        throw new InvalidOperationException(
            $"Không thể tạo hoặc đọc bản chụp PDF hợp đồng gốc cho giao dịch '{candidateSnapshot.TradeId}' trên kho dùng chung.");
    }

    public async Task<SmartCaContractPdfSnapshot?> GetContractSnapshotAsync(
        Guid tradeId,
        CancellationToken cancellationToken = default)
    {
        if (tradeId == Guid.Empty)
        {
            return null;
        }

        var db = GetRequiredDatabase();
        var key = BuildSnapshotKey(tradeId);
        var value = await db.StringGetAsync(key);
        if (!value.HasValue)
        {
            return null;
        }

        try
        {
            var dto = JsonSerializer.Deserialize<SerializedPdfSnapshot>(value.ToString(), JsonOptions);
            if (dto == null || string.IsNullOrWhiteSpace(dto.RawPdfBase64))
            {
                return null;
            }

            if (dto.ExpiresAtUtc <= _utcNow())
            {
                await db.KeyDeleteAsync(key);
                return null;
            }

            return new SmartCaContractPdfSnapshot(
                dto.TradeId,
                Convert.FromBase64String(dto.RawPdfBase64),
                dto.Sha256Hex,
                dto.CreatedAtUtc,
                dto.ExpiresAtUtc);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SmartCaStore] Dữ liệu bản chụp PDF bị hỏng cho TradeId '{TradeId}'.", tradeId);
            return null;
        }
    }

    private IDatabase GetRequiredDatabase()
    {
        if (_redis == null || !_redis.IsConnected)
        {
            throw new InvalidOperationException(
                "Kho lưu trữ phiên ký VNPT SmartCA dùng chung (Redis) hiện không khả dụng. Không thể khởi tạo hoặc xác nhận giao dịch ký số.");
        }

        return _redis.GetDatabase();
    }

    private async Task<SmartCaPendingContractSession?> DeserializeAndValidateSessionAsync(
        string rawJson,
        string key,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = JsonSerializer.Deserialize<SmartCaPendingContractSession>(rawJson, JsonOptions);
            if (session == null)
            {
                return null;
            }

            if (session.ExpiresAtUtc <= _utcNow())
            {
                await RemoveAsync(session, cancellationToken);
                return null;
            }

            return session;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SmartCaStore] Dữ liệu phiên SmartCA bị hỏng cho khóa '{Key}'.", key);
            return null;
        }
    }

    private static string SerializeSnapshot(SmartCaContractPdfSnapshot snapshot)
    {
        var dto = new SerializedPdfSnapshot(
            snapshot.TradeId,
            Convert.ToBase64String(snapshot.RawPdfBytes),
            snapshot.Sha256Hex.Trim().ToLowerInvariant(),
            snapshot.CreatedAtUtc,
            snapshot.ExpiresAtUtc);
        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    private static string BuildTranKey(string tranCode) => $"{TranKeyPrefix}{tranCode.Trim().ToLowerInvariant()}";
    private static string BuildTxKey(string txId) => $"{TxKeyPrefix}{txId.Trim().ToLowerInvariant()}";
    private static string BuildUserKey(Guid tradeId, Guid userId) => $"{UserKeyPrefix}{tradeId:N}:{userId:N}";
    private static string BuildSnapshotKey(Guid tradeId) => $"{SnapshotKeyPrefix}{tradeId:N}";

    private sealed record SerializedPdfSnapshot(
        Guid TradeId,
        string RawPdfBase64,
        string Sha256Hex,
        DateTime CreatedAtUtc,
        DateTime ExpiresAtUtc);
}
