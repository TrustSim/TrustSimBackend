namespace TrustSimBackend.Application.Common.Exceptions;

/// <summary>
/// Ngoại lệ xung đột trạng thái / optimistic concurrency (HTTP 409) cho vòng đời duyệt TransferProof.
/// Luôn đính kèm snapshot mới nhất (đã lược bỏ dữ liệu nội bộ nếu người gọi là người nộp rút hồ sơ).
/// </summary>
public class TransferProofStateConflictException : Exception
{
    public const string DefaultCode = "TRANSFER_PROOF_STATE_CHANGED";

    public string ErrorCode { get; }
    public object Latest { get; }

    public TransferProofStateConflictException(
        string message,
        object latest,
        string errorCode = DefaultCode)
        : base(message)
    {
        ErrorCode = errorCode;
        Latest = latest;
    }
}
