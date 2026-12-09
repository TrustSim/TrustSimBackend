using MediatR;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;

namespace TrustSimBackend.Application.Features.Trade.DTOs.Requests;

public record OpenTransferProofReviewRequest(Guid OpenRequestId);

public record ClaimTransferProofRequest(long? ExpectedVersion);

public record ReassignTransferProofRequest(
    Guid AssigneeUserId,
    string Reason,
    DateTime? ReviewDueAt,
    long? ExpectedVersion);

public record UnassignTransferProofRequest(
    string Reason,
    long? ExpectedVersion);

public record SetTransferProofPriorityRequest(
    bool IsPriority,
    string Reason,
    long? ExpectedVersion);

public record WithdrawTransferProofRequest(
    long? ExpectedVersion = null,
    string? Reason = null);

public record ClaimTransferProofCommand(
    Guid ProofId,
    Guid ActorUserId,
    bool IsAdmin,
    bool IsConsultant,
    long? ExpectedVersion) : IRequest<TransferProofReviewStateDto>;

public record ReassignTransferProofCommand(
    Guid ProofId,
    Guid ActorUserId,
    bool IsAdmin,
    Guid AssigneeUserId,
    string Reason,
    DateTime? ReviewDueAt,
    long? ExpectedVersion) : IRequest<TransferProofReviewStateDto>;

public record UnassignTransferProofCommand(
    Guid ProofId,
    Guid ActorUserId,
    bool IsAdmin,
    string Reason,
    long? ExpectedVersion) : IRequest<TransferProofReviewStateDto>;

public record SetTransferProofPriorityCommand(
    Guid ProofId,
    Guid ActorUserId,
    bool IsAdmin,
    bool IsPriority,
    string Reason,
    long? ExpectedVersion) : IRequest<TransferProofReviewStateDto>;

public record OpenTransferProofReviewCommand(
    Guid ProofId,
    Guid ActorUserId,
    bool IsAdmin,
    bool IsConsultant,
    Guid OpenRequestId) : IRequest<TransferProofReviewDetailDto>;

public record GetTransferProofReviewQueueQuery(
    string? View,
    Guid CurrentUserId,
    bool IsAdmin,
    bool IsConsultant,
    int PageIndex = 1,
    int PageSize = 20,
    Guid? AuctionId = null,
    string? Keyword = null,
    string? SortBy = null,
    string? SortOrder = null) : IRequest<TransferProofQueueResponseDto>;

public record GetTransferProofReviewDetailQuery(
    Guid ProofId,
    Guid CurrentUserId,
    bool IsAdmin,
    bool IsConsultant,
    int EventsPageIndex = 1,
    int EventsPageSize = 20) : IRequest<TransferProofReviewDetailDto>;

public record GetTransferProofReviewEventsQuery(
    Guid ProofId,
    int PageIndex = 1,
    int PageSize = 20) : IRequest<TransferProofEventsResponseDto>;
