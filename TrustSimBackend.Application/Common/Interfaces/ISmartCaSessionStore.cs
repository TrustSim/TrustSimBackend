using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Phiên giao dịch ký số hợp đồng VNPT SmartCA đang chờ người dùng xác nhận trên ứng dụng.
/// Được lưu trong kho dữ liệu dùng chung có thời hạn (Redis) để sống sót qua restart và đa instance.
/// </summary>
public sealed record SmartCaPendingContractSession(
    Guid TradeId,
    Guid UserId,
    SignatureRole Role,
    string CitizenId,
    string SerialNumber,
    string CertificateDataBase64,
    string TransactionId,
    string TranCode,
    string DocId,
    string DataToBeSignedHex,
    string IpAddress,
    string UserAgent,
    DateTime CreatedAt,
    DateTime ExpiresAtUtc);

/// <summary>
/// Bản chụp PDF hợp đồng gốc (raw bytes + SHA-256 hex) dùng để đảm bảo cả Bên Mua, Bên Bán
/// và hàng đợi niêm phong PAdES đều ký/niêm phong trên cùng một tệp PDF duy nhất.
/// </summary>
public sealed record SmartCaContractPdfSnapshot(
    Guid TradeId,
    byte[] RawPdfBytes,
    string Sha256Hex,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc);

/// <summary>
/// Kho lưu trữ dùng chung có thời hạn cho phiên ký SmartCA và bản chụp PDF hợp đồng gốc.
/// </summary>
public interface ISmartCaSessionStore
{
    Task SaveAsync(
        SmartCaPendingContractSession session,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    Task<SmartCaPendingContractSession?> GetAsync(
        string tranCodeOrTransactionId,
        CancellationToken cancellationToken = default);

    Task<SmartCaPendingContractSession?> GetLatestForUserAsync(
        Guid tradeId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task RemoveAsync(
        SmartCaPendingContractSession session,
        CancellationToken cancellationToken = default);

    Task SaveContractSnapshotAsync(
        SmartCaContractPdfSnapshot snapshot,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lưu bản chụp PDF hợp đồng gốc theo cơ chế nguyên tử (SET NX).
    /// Nếu bản chụp đã tồn tại do bên còn lại khởi tạo đồng thời, trả về bản chụp thắng cuộc hiện có.
    /// </summary>
    Task<SmartCaContractPdfSnapshot> GetOrCreateContractSnapshotAsync(
        SmartCaContractPdfSnapshot candidateSnapshot,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    Task<SmartCaContractPdfSnapshot?> GetContractSnapshotAsync(
        Guid tradeId,
        CancellationToken cancellationToken = default);
}
