using Microsoft.AspNetCore.Http;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Domain.Filters;

namespace TrustSimBackend.Application.Features.Dispute;

public class DisputeReviewSettings
{
    public int SlaHours { get; set; } = 48;
    public int AftercareDays { get; set; } = 30;
}

public record DisputeCreateRequest(Guid TradeTransactionId, string Reason, string Category = "OTHER",
    Guid? CreateRequestId = null, List<Guid>? AssetIds = null);
public record DisputeMutationRequest(long? ExpectedVersion, Guid? AssigneeUserId = null, string? Reason = null,
    DateTime? ReviewDueAt = null, bool IsPriority = false, string? ResolutionStatus = null,
    string? ResolutionNotes = null, Guid? RequestId = null, List<Guid>? AssetIds = null,
    string? EvidenceParty = null, DateTime? EvidenceDueAt = null);
public record DisputeEvidenceRequestDto(string Party, string Instructions, DateTime DueAt, long RequestedAtVersion, bool IsAnswered = false);
public record DisputeEligibilityDto(bool CanCreateDispute, string? Reason, Guid? ExistingDisputeId, bool IsOnHold);
public record DisputeCapabilities(bool CanClaim, bool CanResolve, bool CanReassign, bool CanUnassign,
    bool CanSetPriority, bool CanAddNote, bool CanAddEvidence);
public record DisputeHoldDto(Guid Id, Guid TicketId, Guid TradeId, long Version, DateTime HeldAtUtc,
    bool IsActive, bool CanResume, string? ReleaseReason);
public record DisputeEvidenceDto(Guid Id, Guid UploadedByUserId, DateTime UploadedAtUtc,
    string FileName, string ContentType, int Size, string? Description, string ContentUrl);
public record DisputeEventDto(Guid Id, string Action, string? Reason, DateTime OccurredAtUtc,
    long TicketVersion, string? ActorDisplayName, bool IsInternal, string? FromStatus, string? ToStatus,
    Guid? FromAssigneeId, Guid? ToAssigneeId, DateTime? OldReviewDueAt, DateTime? NewReviewDueAt);
public class DisputeViewDto
{
    public Guid Id { get; set; }
    public Guid TradeTransactionId { get; set; }
    public string TradeTransactionCode { get; set; } = "";
    public Guid ComplainantId { get; set; }
    public string Reason { get; set; } = "";
    public string Category { get; set; } = "OTHER";
    public string Status { get; set; } = "";
    public DateTime CreatedDate { get; set; }
    public DateTime UpdatedAt { get; set; }
    public long Version { get; set; }
    public Guid? AssignedToUserId { get; set; }
    public string? AssignedToDisplayName { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public DateTime? ReviewDueAt { get; set; }
    public bool IsPriority { get; set; }
    public string? PriorityReason { get; set; }
    public bool IsOverdue { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public DisputeResolutionDto? Resolution { get; set; }
    public string? AdminResolutionNotes { get; set; }
    public DateTime ServerTimeUtc { get; set; }
    public DisputeCapabilities Capabilities { get; set; } = new(false, false, false, false, false, false, false);
    public DisputeHoldDto? Hold { get; set; }
    public DisputeEvidenceRequestDto? EvidenceRequest { get; set; }
    public List<DisputeEvidenceDto> Proofs { get; set; } = [];
}

public interface IDisputeWorkflow
{
    Task<DisputeEligibilityDto> EligibilityAsync(Guid tradeId, CancellationToken ct);
    Task<Guid?> FindActiveHoldTicketAsync(Guid tradeId, CancellationToken ct);
    Task<DisputeViewDto> CreateAsync(DisputeCreateRequest request, CancellationToken ct);
    Task<DisputeViewDto> DetailAsync(Guid id, bool staffOnly, CancellationToken ct);
    Task<PagedResult<DisputeViewDto>> ListAsync(DisputeQueryFilter filter, string? view, bool staffOnly, CancellationToken ct);
    Task<PagedResult<DisputeEventDto>> EventsAsync(Guid id, bool staffOnly, int pageIndex, int pageSize, CancellationToken ct);
    Task<DisputeViewDto> MutateAsync(Guid id, string action, DisputeMutationRequest request, CancellationToken ct);
    Task<Guid> UploadAsync(Guid tradeId, IFormFile file, CancellationToken ct);
    Task<(byte[] Content, string ContentType, string FileName)> ContentAsync(Guid id, Guid assetId, CancellationToken ct);
    Task<PagedResult<DisputeHoldDto>> HoldsAsync(int pageIndex, int pageSize, CancellationToken ct);
    Task<DisputeHoldDto> ResumeAsync(Guid id, DisputeMutationRequest request, CancellationToken ct);
}
