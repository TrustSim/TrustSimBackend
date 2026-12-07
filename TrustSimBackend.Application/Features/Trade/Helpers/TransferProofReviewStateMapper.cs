using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.Trade.Helpers;

/// <summary>
/// Helper tính toán capabilities, quá hạn SLA và chuyển đổi snapshot/detail cho luồng TransferProof review.
/// </summary>
public static class TransferProofReviewStateMapper
{
    public static string ResolveDisplayName(UserAccount? user, Guid? fallbackUserId = null)
    {
        var fullName = user?.UserProfile?.FullName?.Trim();
        if (!string.IsNullOrWhiteSpace(fullName))
        {
            return fullName;
        }

        var userName = user?.UserName?.Trim();
        if (!string.IsNullOrWhiteSpace(userName))
        {
            return userName;
        }

        if (fallbackUserId.HasValue && fallbackUserId.Value != Guid.Empty)
        {
            return $"Nhân viên #{fallbackUserId.Value.ToString("N")[..6].ToUpperInvariant()}";
        }

        return "Nhân viên hệ thống";
    }

    public static string ResolveDisplayName(string? fullName, string? userName, Guid? fallbackUserId = null)
    {
        if (!string.IsNullOrWhiteSpace(fullName))
        {
            return fullName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(userName))
        {
            return userName.Trim();
        }

        if (fallbackUserId.HasValue && fallbackUserId.Value != Guid.Empty)
        {
            return $"Nhân viên #{fallbackUserId.Value.ToString("N")[..6].ToUpperInvariant()}";
        }

        return "Nhân viên hệ thống";
    }

    public static bool IsOverdue(ProofStatus status, DateTime? reviewDueAt, DateTime serverNowUtc)
    {
        // dueAt == now chưa quá hạn; quá hạn khi < now
        return status == ProofStatus.PENDING && reviewDueAt.HasValue && reviewDueAt.Value < serverNowUtc;
    }

    public static TransferProofReviewCapabilitiesDto ComputeCapabilities(
        ProofStatus status,
        Guid? assignedToUserId,
        Guid currentUserId,
        bool isAdmin,
        bool isConsultant)
    {
        var isStaff = isAdmin || isConsultant;
        var isPending = status == ProofStatus.PENDING;
        var isUnassigned = !assignedToUserId.HasValue;
        var isCurrentAssignee = assignedToUserId.HasValue && assignedToUserId.Value == currentUserId;

        return new TransferProofReviewCapabilitiesDto(
            CanClaim: isPending && isStaff && isUnassigned,
            CanReview: isPending && isStaff && isCurrentAssignee,
            CanReassign: isPending && isAdmin && !isUnassigned,
            CanUnassign: isPending && isAdmin && !isUnassigned,
            CanSetPriority: isPending && isAdmin);
    }

    public static TransferProofReviewStateDto MapToStateDto(
        TransferProof proof,
        Guid currentUserId,
        bool isAdmin,
        bool isConsultant,
        DateTime serverNowUtc)
    {
        var assigneeName = proof.AssignedToUserId.HasValue
            ? ResolveDisplayName(proof.AssignedToUser, proof.AssignedToUserId)
            : null;

        var updatedAt = proof.UpdatedDate != default ? proof.UpdatedDate : proof.CreatedDate;
        var capabilities = ComputeCapabilities(
            proof.ProofStatus,
            proof.AssignedToUserId,
            currentUserId,
            isAdmin,
            isConsultant);

        return new TransferProofReviewStateDto(
            ProofId: proof.Id,
            ProofStatus: proof.ProofStatus.ToString(),
            Version: proof.Version,
            UpdatedAt: updatedAt,
            AssignedToUserId: proof.AssignedToUserId,
            AssignedToDisplayName: assigneeName,
            ClaimedAt: proof.ClaimedAt,
            ReviewDueAt: proof.ReviewDueAt,
            IsPriority: proof.IsPriority,
            PriorityReason: proof.PriorityReason,
            PrioritySetAt: proof.PrioritySetAt,
            IsOverdue: IsOverdue(proof.ProofStatus, proof.ReviewDueAt, serverNowUtc),
            ServerTimeUtc: serverNowUtc,
            Capabilities: capabilities);
    }

    public static TransferProofWithdrawConflictStateDto MapToRedactedWithdrawConflictDto(
        TransferProof proof,
        DateTime serverNowUtc)
    {
        var updatedAt = proof.UpdatedDate != default ? proof.UpdatedDate : proof.CreatedDate;
        return new TransferProofWithdrawConflictStateDto(
            ProofId: proof.Id,
            ProofStatus: proof.ProofStatus.ToString(),
            Version: proof.Version,
            UpdatedAt: updatedAt,
            ServerTimeUtc: serverNowUtc);
    }

    public static TransferProofReviewEventDto MapToEventDto(TransferProofReviewEvent ev)
    {
        return new TransferProofReviewEventDto(
            Id: ev.Id,
            TransferProofId: ev.TransferProofId,
            ActorUserId: ev.ActorUserId,
            ActorDisplayName: ev.ActorDisplayNameSnapshot,
            Action: ev.Action.ToString(),
            Reason: ev.Reason,
            FromStatus: ev.FromStatus?.ToString(),
            ToStatus: ev.ToStatus?.ToString(),
            FromAssigneeUserId: ev.FromAssigneeUserId,
            ToAssigneeUserId: ev.ToAssigneeUserId,
            OldReviewDueAt: ev.OldReviewDueAt,
            NewReviewDueAt: ev.NewReviewDueAt,
            ProofVersion: ev.ProofVersion,
            MetadataJson: ev.MetadataJson,
            OccurredAtUtc: ev.OccurredAtUtc);
    }

    public static TransferProofReviewDetailDto MapToDetailDto(
        TransferProof proof,
        TradeTransaction? trade,
        IReadOnlyList<TransferProofReviewEvent> events,
        int totalEventsCount,
        int eventsPageIndex,
        int eventsPageSize,
        Guid currentUserId,
        bool isAdmin,
        bool isConsultant,
        DateTime serverNowUtc)
    {
        var state = MapToStateDto(proof, currentUserId, isAdmin, isConsultant, serverNowUtc);
        var images = proof.Images
            .OrderBy(i => i.SortOrder)
            .ThenBy(i => i.CreatedDate)
            .Select(i => new TransferProofImageDto(
                i.Id,
                i.ImageUrl,
                i.FileName,
                i.ContentType,
                i.FileSizeBytes,
                i.SortOrder))
            .ToList();

        var mappedEvents = events.Select(MapToEventDto).ToList();
        var pagedEvents = new PagedResult<TransferProofReviewEventDto>(
            mappedEvents,
            totalEventsCount,
            eventsPageIndex,
            eventsPageSize);

        return new TransferProofReviewDetailDto(
            State: state,
            AuctionId: proof.AuctionId,
            TradeId: trade?.Id,
            TradeTransactionCode: trade?.TradeTransactionCode,
            AuctionCode: trade?.Auction?.AuctionCode ?? proof.Auction?.AuctionCode,
            SimPhoneNumber: trade?.SimNumber?.PhoneNumber,
            ProofType: proof.ProofType.ToString(),
            Description: proof.Description,
            RejectionReason: proof.RejectionReason,
            SubmittedByUserId: proof.SubmittedByUserId,
            SubmitterDisplayName: ResolveDisplayName(proof.SubmittedByUser, proof.SubmittedByUserId),
            VerifiedByAdminId: proof.VerifiedByAdminId,
            VerifiedAt: proof.VerifiedAt,
            WithdrawnAt: proof.WithdrawnAt,
            CreatedAt: proof.CreatedDate,
            Images: images,
            Events: pagedEvents);
    }

    public static void EnsureNoConflictOfInterest(
        Guid staffUserId,
        TradeTransaction? trade,
        TransferProof? proof,
        string actionDescription = "xử lý hồ sơ bằng chứng")
    {
        if (staffUserId == Guid.Empty)
        {
            return;
        }

        var isPartyToTrade = trade != null && (trade.BuyerId == staffUserId || trade.SellerId == staffUserId);
        var isSubmitter = proof != null && proof.SubmittedByUserId == staffUserId;
        if (isPartyToTrade || isSubmitter)
        {
            throw new ForbiddenAccessException(
                $"Xung đột lợi ích: nhân viên là Bên Mua/Bên Bán hoặc người nộp hồ sơ nên không được phép {actionDescription}.");
        }
    }
}
