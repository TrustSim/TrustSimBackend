using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Application.Features.Trade.DTOs.Responses;

public record TransferProofReviewCapabilitiesDto(
    bool CanClaim,
    bool CanReview,
    bool CanReassign,
    bool CanUnassign,
    bool CanSetPriority);

/// <summary>
/// Snapshot trạng thái khóa mềm và quyền thao tác cho staff (ADMIN / CONSULTANT).
/// </summary>
public record TransferProofReviewStateDto(
    Guid ProofId,
    string ProofStatus,
    long Version,
    DateTime UpdatedAt,
    Guid? AssignedToUserId,
    string? AssignedToDisplayName,
    DateTime? ClaimedAt,
    DateTime? ReviewDueAt,
    bool IsPriority,
    string? PriorityReason,
    DateTime? PrioritySetAt,
    bool IsOverdue,
    DateTime ServerTimeUtc,
    TransferProofReviewCapabilitiesDto Capabilities);

/// <summary>
/// Snapshot xung đột đã lược bỏ thông tin nhân viên nội bộ dành riêng cho người nộp rút hồ sơ (409 withdraw conflict).
/// </summary>
public record TransferProofWithdrawConflictStateDto(
    Guid ProofId,
    string ProofStatus,
    long Version,
    DateTime UpdatedAt,
    DateTime ServerTimeUtc);

public record TransferProofReviewEventDto(
    Guid Id,
    Guid TransferProofId,
    Guid ActorUserId,
    string ActorDisplayName,
    string Action,
    string? Reason,
    string? FromStatus,
    string? ToStatus,
    Guid? FromAssigneeUserId,
    Guid? ToAssigneeUserId,
    DateTime? OldReviewDueAt,
    DateTime? NewReviewDueAt,
    long ProofVersion,
    string? MetadataJson,
    DateTime OccurredAtUtc);

public record TransferProofQueueItemDto(
    Guid ProofId,
    Guid AuctionId,
    Guid TradeId,
    string TradeTransactionCode,
    string AuctionCode,
    string SimPhoneNumber,
    string ProofType,
    string ProofStatus,
    long Version,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    Guid? AssignedToUserId,
    string? AssignedToDisplayName,
    DateTime? ClaimedAt,
    DateTime? ReviewDueAt,
    bool IsPriority,
    string? PriorityReason,
    DateTime? PrioritySetAt,
    bool IsOverdue,
    int ImageCount,
    string? Description,
    Guid SubmittedByUserId,
    string SubmitterDisplayName,
    DateTime ServerTimeUtc,
    TransferProofReviewCapabilitiesDto Capabilities);

public record TransferProofQueueResponseDto(
    string View,
    int PageIndex,
    int PageSize,
    int TotalCount,
    int TotalPages,
    DateTime ServerTimeUtc,
    IReadOnlyList<TransferProofQueueItemDto> Items);

public record TransferProofEventsResponseDto(
    Guid ProofId,
    int PageIndex,
    int PageSize,
    int TotalCount,
    int TotalPages,
    DateTime ServerTimeUtc,
    IReadOnlyList<TransferProofReviewEventDto> Items);

public record TransferProofReviewDetailDto(
    TransferProofReviewStateDto State,
    Guid AuctionId,
    Guid? TradeId,
    string? TradeTransactionCode,
    string? AuctionCode,
    string? SimPhoneNumber,
    string ProofType,
    string? Description,
    string? RejectionReason,
    Guid SubmittedByUserId,
    string SubmitterDisplayName,
    Guid? VerifiedByAdminId,
    DateTime? VerifiedAt,
    DateTime? WithdrawnAt,
    DateTime CreatedAt,
    IReadOnlyList<TransferProofImageDto> Images,
    PagedResult<TransferProofReviewEventDto> Events);
