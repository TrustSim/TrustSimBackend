using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Domain.Repositories;

/// <summary>
/// Các chế độ lọc hàng đợi duyệt hồ sơ bằng chứng chuyển nhượng SIM.
/// </summary>
public enum TransferProofQueueView
{
    UNASSIGNED = 0,
    MINE = 1,
    OVERDUE = 2,
    PRIORITY = 3
}

/// <summary>
/// Kết quả một thao tác chuyển trạng thái nguyên tử (CAS) trên TransferProof.
/// </summary>
public record TransferProofAtomicTransitionResult(
    bool Succeeded,
    long NewVersion,
    bool IsNoOp = false);

/// <summary>
/// Tham số truy vấn hàng đợi duyệt hồ sơ tại CSDL.
/// </summary>
public record TransferProofQueueQuery(
    TransferProofQueueView View,
    Guid CurrentUserId,
    DateTime ServerNowUtc,
    int PageIndex = 1,
    int PageSize = 20,
    Guid? AuctionId = null,
    string? Keyword = null,
    string? SortBy = null,
    string? SortOrder = null);

/// <summary>
/// Dữ liệu projection nhẹ từ CSDL cho một item trong hàng đợi duyệt (không tải danh sách ảnh).
/// </summary>
public record TransferProofQueueRow(
    Guid ProofId,
    Guid AuctionId,
    Guid TradeId,
    string TradeTransactionCode,
    string AuctionCode,
    string SimPhoneNumber,
    TransferProofType ProofType,
    ProofStatus ProofStatus,
    long Version,
    DateTime CreatedDate,
    DateTime UpdatedDate,
    Guid? AssignedToUserId,
    string? AssignedToFullName,
    string? AssignedToUserName,
    DateTime? ClaimedAt,
    DateTime? ReviewDueAt,
    bool IsPriority,
    string? PriorityReason,
    DateTime? PrioritySetAt,
    int ImageCount,
    string? Description,
    Guid SubmittedByUserId,
    string? SubmitterFullName,
    string? SubmitterUserName);

/// <summary>
/// Repository chuyên trách các primitive nguyên tử (CAS/lock), kiểm toán append-only,
/// durable outbox và truy vấn hàng đợi 4 view cho TransferProof review.
/// Không tự tạo hay commit transaction riêng; caller (handler) quản lý transaction qua IUnitOfWork.
/// </summary>
public interface ITransferProofReviewRepository
{
    /// <summary>
    /// Khóa dòng parent TradeTransaction theo thứ tự lock chuẩn (trade/transfer -> proof -> wallet/ledger).
    /// Trên PostgreSQL chạy SELECT ... FOR UPDATE trong transaction hiện tại của caller.
    /// </summary>
    Task<bool> TryAcquireTradeLockAsync(Guid tradeId, CancellationToken cancellationToken = default);

    Task<TransferProofAtomicTransitionResult> TryClaimAsync(
        Guid proofId,
        long expectedVersion,
        Guid actorUserId,
        string actorDisplayName,
        DateTime claimedAtUtc,
        DateTime reviewDueAtUtc,
        CancellationToken cancellationToken = default);

    Task<TransferProofAtomicTransitionResult> TryReassignAsync(
        Guid proofId,
        long expectedVersion,
        Guid expectedCurrentAssigneeId,
        Guid newAssigneeUserId,
        Guid actorUserId,
        string actorDisplayName,
        string reason,
        DateTime nowUtc,
        DateTime? newReviewDueAtUtc,
        CancellationToken cancellationToken = default);

    Task<TransferProofAtomicTransitionResult> TryUnassignAsync(
        Guid proofId,
        long expectedVersion,
        Guid actorUserId,
        string actorDisplayName,
        string reason,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    Task<TransferProofAtomicTransitionResult> TrySetPriorityAsync(
        Guid proofId,
        long expectedVersion,
        bool isPriority,
        string reason,
        Guid actorUserId,
        string actorDisplayName,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    Task<TransferProofAtomicTransitionResult> TryCompleteReviewDecisionAsync(
        Guid proofId,
        long expectedVersion,
        Guid? requiredAssigneeUserId,
        ProofStatus targetStatus,
        string? rejectionReason,
        Guid actorUserId,
        string actorDisplayName,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    Task<TransferProofAtomicTransitionResult> TryWithdrawAsync(
        Guid proofId,
        long expectedVersion,
        Guid actorUserId,
        string actorDisplayName,
        string? reason,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ghi nhận sự kiện OPENED theo khóa chống trùng (TransferProofId, ActorUserId, OpenRequestId).
    /// Không tăng TransferProof.Version hoặc UpdatedDate. Trả về true nếu tạo mới, false nếu đã tồn tại.
    /// </summary>
    Task<bool> TryAppendOpenedEventAsync(
        Guid proofId,
        Guid actorUserId,
        string actorDisplayName,
        Guid openRequestId,
        long proofVersion,
        ProofStatus currentStatus,
        Guid? currentAssigneeUserId,
        DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Đọc mới bản ghi TransferProof ở chế độ AsNoTracking kèm thông tin assignee/submitter/images để trả 409 latest hoặc detail.
    /// </summary>
    Task<TransferProof?> GetProofFreshNoTrackingAsync(Guid proofId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Truy vấn hàng đợi duyệt phân trang lọc trực tiếp tại DB theo 4 view (UNASSIGNED, MINE, OVERDUE, PRIORITY).
    /// </summary>
    Task<(IReadOnlyList<TransferProofQueueRow> Items, int TotalCount)> GetQueuePagedAsync(
        TransferProofQueueQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Đọc timeline kiểm toán phân trang theo thứ tự xác định (OccurredAtUtc ASC, Id ASC).
    /// </summary>
    Task<(IReadOnlyList<TransferProofReviewEvent> Items, int TotalCount)> GetEventsPagedAsync(
        Guid proofId,
        int pageIndex,
        int pageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ghi durable outbox message trong cùng transaction hiện tại (chống trùng theo DeduplicationKey).
    /// </summary>
    Task<bool> TryEnqueueOutboxMessageAsync(
        TransferProofOutboxMessage message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lấy các outbox message đang PENDING để consumer xử lý sau commit.
    /// </summary>
    Task<IReadOnlyList<TransferProofOutboxMessage>> GetPendingOutboxMessagesAsync(
        int batchSize = 20,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Thuê (claim/lease) nguyên tử một lô outbox message đủ điều kiện chạy (PENDING đến hạn hoặc PROCESSING đã hết lease).
    /// Trên PostgreSQL dùng FOR UPDATE SKIP LOCKED để nhiều worker chạy đồng thời không xử lý trùng cùng message.
    /// </summary>
    Task<IReadOnlyList<TransferProofOutboxMessage>> ClaimOutboxBatchAsync(
        string workerId,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        int batchSize = 10,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Đánh dấu outbox message đã xử lý thành công.
    /// </summary>
    Task MarkOutboxProcessedAsync(
        Guid messageId,
        DateTime processedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ghi nhận lỗi xử lý outbox message: tăng Attempts, lập lịch retry có backoff hoặc chuyển sang MANUAL_RECOVERY_REQUIRED khi quá maxAttempts.
    /// </summary>
    Task MarkOutboxFailedAsync(
        Guid messageId,
        string errorMessage,
        DateTime nowUtc,
        int maxAttempts = 5,
        TimeSpan? retryDelay = null,
        CancellationToken cancellationToken = default);
}
