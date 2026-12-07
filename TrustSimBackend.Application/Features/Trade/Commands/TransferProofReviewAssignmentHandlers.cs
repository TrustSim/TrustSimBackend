using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Helpers;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Commands;

/// <summary>
/// Các handler xử lý nhận xử lý (claim), chuyển người (reassign), mở khóa (unassign),
/// đặt ưu tiên (priority) và ghi nhận mở hồ sơ (open) với khóa mềm nguyên tử và audit append-only.
/// </summary>
public class TransferProofReviewAssignmentHandlers :
    IRequestHandler<ClaimTransferProofCommand, TransferProofReviewStateDto>,
    IRequestHandler<ReassignTransferProofCommand, TransferProofReviewStateDto>,
    IRequestHandler<UnassignTransferProofCommand, TransferProofReviewStateDto>,
    IRequestHandler<SetTransferProofPriorityCommand, TransferProofReviewStateDto>,
    IRequestHandler<OpenTransferProofReviewCommand, TransferProofReviewDetailDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISystemClock _clock;
    private readonly TransferProofReviewSettings _settings;
    private readonly ILogger<TransferProofReviewAssignmentHandlers> _logger;

    public TransferProofReviewAssignmentHandlers(
        IUnitOfWork unitOfWork,
        ISystemClock clock,
        IOptions<TransferProofReviewSettings> settings,
        ILogger<TransferProofReviewAssignmentHandlers> logger)
    {
        _unitOfWork = unitOfWork;
        _clock = clock;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<TransferProofReviewStateDto> Handle(ClaimTransferProofCommand request, CancellationToken cancellationToken)
    {
        EnsureStaff(request.ActorUserId, request.IsAdmin, request.IsConsultant);
        var expectedVersion = ValidateExpectedVersion(request.ExpectedVersion);
        var slaHours = _settings.GetValidatedSlaHours();
        var nowUtc = _clock.UtcNow;
        var dueAtUtc = nowUtc.AddHours(slaHours);

        var current = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");
        var trade = _unitOfWork.TradeTransactions != null
            ? await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(current.AuctionId, cancellationToken)
            : null;
        TransferProofReviewStateMapper.EnsureNoConflictOfInterest(
            request.ActorUserId,
            trade,
            current,
            "nhận xử lý hồ sơ bằng chứng");

        if (current.Auction?.AssignedProofReviewerId is { } existingAuctionReviewerId
            && existingAuctionReviewerId != request.ActorUserId)
        {
            await ThrowFreshStaffConflictAsync(
                request.ProofId,
                request.ActorUserId,
                request.IsAdmin,
                request.IsConsultant,
                "Phiên đấu giá này đã được nhân viên khác nhận duyệt (Claim).",
                cancellationToken);
        }

        var actor = await _unitOfWork.Users.GetByIdAsync(request.ActorUserId, cancellationToken);
        var actorName = TransferProofReviewStateMapper.ResolveDisplayName(actor, request.ActorUserId);

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await _unitOfWork.TransferProofReviews.TryClaimAsync(
                request.ProofId,
                expectedVersion,
                request.ActorUserId,
                actorName,
                nowUtc,
                dueAtUtc,
                cancellationToken);

            if (!result.Succeeded)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                _unitOfWork.ClearChangeTracker();
                await ThrowFreshStaffConflictAsync(
                    request.ProofId,
                    request.ActorUserId,
                    request.IsAdmin,
                    request.IsConsultant,
                    "Hồ sơ bằng chứng đã thay đổi trạng thái hoặc đã có nhân viên khác nhận xử lý.",
                    cancellationToken);
            }

            await _unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch (TransferProofStateConflictException)
        {
            throw;
        }
        catch (NotFoundException)
        {
            throw;
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        _logger.LogInformation(
            "[ProofReview] Action=CLAIMED ProofId={ProofId} ActorId={ActorId} ExpectedVersion={ExpectedVersion} NewVersion={NewVersion} Result=SUCCESS",
            request.ProofId, request.ActorUserId, expectedVersion, expectedVersion + 1);

        var latest = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");

        return TransferProofReviewStateMapper.MapToStateDto(latest, request.ActorUserId, request.IsAdmin, request.IsConsultant, _clock.UtcNow);
    }

    public async Task<TransferProofReviewStateDto> Handle(ReassignTransferProofCommand request, CancellationToken cancellationToken)
    {
        EnsureAdmin(request.ActorUserId, request.IsAdmin);
        var expectedVersion = ValidateExpectedVersion(request.ExpectedVersion);
        var reason = ValidateRequiredReason(request.Reason, "Lý do chuyển người xử lý");
        var nowUtc = _clock.UtcNow;

        DateTime? validatedDueAt = null;
        if (request.ReviewDueAt.HasValue)
        {
            var due = request.ReviewDueAt.Value;
            if (due.Kind == DateTimeKind.Unspecified)
            {
                throw new BadRequestException("Thời hạn xử lý (reviewDueAt) phải ở chuẩn UTC (có hậu tố Z hoặc offset UTC).");
            }
            var dueUtc = due.ToUniversalTime();
            if (dueUtc <= nowUtc)
            {
                throw new BadRequestException("Thời hạn xử lý mới (reviewDueAt) phải nằm trong tương lai (UTC).");
            }
            validatedDueAt = dueUtc;
        }

        if (request.AssigneeUserId == Guid.Empty)
        {
            throw new BadRequestException("ID nhân viên được chuyển giao (assigneeUserId) không hợp lệ.");
        }

        var targetUser = await _unitOfWork.Users.GetByIdAsync(request.AssigneeUserId, cancellationToken);
        if (targetUser == null || !targetUser.IsActive || targetUser.IsDeleted)
        {
            throw new BadRequestException("Nhân viên đích không tồn tại hoặc tài khoản đang bị vô hiệu hóa.");
        }

        if (targetUser.Role != UserRole.ADMIN && targetUser.Role != UserRole.CONSULTANT)
        {
            throw new BadRequestException("Nhân viên đích không có vai trò hợp lệ (ADMIN hoặc CONSULTANT) để xử lý hồ sơ.");
        }

        var current = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken);
        if (current == null)
        {
            throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");
        }

        var trade = _unitOfWork.TradeTransactions != null
            ? await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(current.AuctionId, cancellationToken)
            : null;
        TransferProofReviewStateMapper.EnsureNoConflictOfInterest(
            request.ActorUserId,
            trade,
            current,
            "điều phối hồ sơ bằng chứng");
        TransferProofReviewStateMapper.EnsureNoConflictOfInterest(
            request.AssigneeUserId,
            trade,
            current,
            "được chuyển giao xử lý hồ sơ bằng chứng");

        if (current.ProofStatus != ProofStatus.PENDING
            || !current.AssignedToUserId.HasValue
            || current.AssignedToUserId.Value == request.AssigneeUserId
            || current.Version != expectedVersion)
        {
            var msg = !current.AssignedToUserId.HasValue
                ? "Hồ sơ chưa được gán cho nhân viên nào, không thể chuyển người xử lý."
                : current.AssignedToUserId.Value == request.AssigneeUserId
                    ? "Nhân viên đích đang là người xử lý hiện tại của hồ sơ này."
                    : "Trạng thái hoặc phiên bản hồ sơ đã thay đổi, vui lòng tải lại trước khi chuyển người.";

            throw new TransferProofStateConflictException(
                msg,
                TransferProofReviewStateMapper.MapToStateDto(current, request.ActorUserId, isAdmin: true, isConsultant: false, _clock.UtcNow));
        }

        var actor = await _unitOfWork.Users.GetByIdAsync(request.ActorUserId, cancellationToken);
        var actorName = TransferProofReviewStateMapper.ResolveDisplayName(actor, request.ActorUserId);

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await _unitOfWork.TransferProofReviews.TryReassignAsync(
                request.ProofId,
                expectedVersion,
                current.AssignedToUserId.Value,
                request.AssigneeUserId,
                request.ActorUserId,
                actorName,
                reason,
                nowUtc,
                validatedDueAt,
                cancellationToken);

            if (!result.Succeeded)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                _unitOfWork.ClearChangeTracker();
                await ThrowFreshStaffConflictAsync(
                    request.ProofId,
                    request.ActorUserId,
                    isAdmin: true,
                    isConsultant: false,
                    "Hồ sơ đã thay đổi trong lúc chuyển người xử lý.",
                    cancellationToken);
            }

            await _unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch (TransferProofStateConflictException)
        {
            throw;
        }
        catch (NotFoundException)
        {
            throw;
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        _logger.LogInformation(
            "[ProofReview] Action=REASSIGNED ProofId={ProofId} ActorId={ActorId} ToAssigneeId={ToAssigneeId} ExpectedVersion={ExpectedVersion} NewVersion={NewVersion} Result=SUCCESS",
            request.ProofId, request.ActorUserId, request.AssigneeUserId, expectedVersion, expectedVersion + 1);

        var latest = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");

        return TransferProofReviewStateMapper.MapToStateDto(latest, request.ActorUserId, isAdmin: true, isConsultant: false, _clock.UtcNow);
    }

    public async Task<TransferProofReviewStateDto> Handle(UnassignTransferProofCommand request, CancellationToken cancellationToken)
    {
        EnsureAdmin(request.ActorUserId, request.IsAdmin);
        var expectedVersion = ValidateExpectedVersion(request.ExpectedVersion);
        var reason = ValidateRequiredReason(request.Reason, "Lý do mở khóa hồ sơ");
        var nowUtc = _clock.UtcNow;

        var current = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");
        var trade = _unitOfWork.TradeTransactions != null
            ? await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(current.AuctionId, cancellationToken)
            : null;
        TransferProofReviewStateMapper.EnsureNoConflictOfInterest(
            request.ActorUserId,
            trade,
            current,
            "mở khóa hồ sơ bằng chứng");

        var actor = await _unitOfWork.Users.GetByIdAsync(request.ActorUserId, cancellationToken);
        var actorName = TransferProofReviewStateMapper.ResolveDisplayName(actor, request.ActorUserId);

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await _unitOfWork.TransferProofReviews.TryUnassignAsync(
                request.ProofId,
                expectedVersion,
                request.ActorUserId,
                actorName,
                reason,
                nowUtc,
                cancellationToken);

            if (!result.Succeeded)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                _unitOfWork.ClearChangeTracker();
                await ThrowFreshStaffConflictAsync(
                    request.ProofId,
                    request.ActorUserId,
                    isAdmin: true,
                    isConsultant: false,
                    "Hồ sơ đã thay đổi trạng thái hoặc hiện không có nhân viên giữ khóa.",
                    cancellationToken);
            }

            await _unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch (TransferProofStateConflictException)
        {
            throw;
        }
        catch (NotFoundException)
        {
            throw;
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        _logger.LogInformation(
            "[ProofReview] Action=UNASSIGNED ProofId={ProofId} ActorId={ActorId} ExpectedVersion={ExpectedVersion} NewVersion={NewVersion} Result=SUCCESS",
            request.ProofId, request.ActorUserId, expectedVersion, expectedVersion + 1);

        var latest = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");

        return TransferProofReviewStateMapper.MapToStateDto(latest, request.ActorUserId, isAdmin: true, isConsultant: false, _clock.UtcNow);
    }

    public async Task<TransferProofReviewStateDto> Handle(SetTransferProofPriorityCommand request, CancellationToken cancellationToken)
    {
        EnsureAdmin(request.ActorUserId, request.IsAdmin);
        var expectedVersion = ValidateExpectedVersion(request.ExpectedVersion);
        var reason = ValidateRequiredReason(request.Reason, "Lý do thay đổi mức ưu tiên");
        var nowUtc = _clock.UtcNow;

        var current = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");
        var trade = _unitOfWork.TradeTransactions != null
            ? await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(current.AuctionId, cancellationToken)
            : null;
        TransferProofReviewStateMapper.EnsureNoConflictOfInterest(
            request.ActorUserId,
            trade,
            current,
            "thay đổi mức ưu tiên hồ sơ bằng chứng");

        var actor = await _unitOfWork.Users.GetByIdAsync(request.ActorUserId, cancellationToken);
        var actorName = TransferProofReviewStateMapper.ResolveDisplayName(actor, request.ActorUserId);

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await _unitOfWork.TransferProofReviews.TrySetPriorityAsync(
                request.ProofId,
                expectedVersion,
                request.IsPriority,
                reason,
                request.ActorUserId,
                actorName,
                nowUtc,
                cancellationToken);

            if (!result.Succeeded)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                _unitOfWork.ClearChangeTracker();
                await ThrowFreshStaffConflictAsync(
                    request.ProofId,
                    request.ActorUserId,
                    isAdmin: true,
                    isConsultant: false,
                    "Hồ sơ đã thay đổi trạng thái hoặc phiên bản, không thể cập nhật ưu tiên.",
                    cancellationToken);
            }

            await _unitOfWork.CommitTransactionAsync(cancellationToken);

            _logger.LogInformation(
                "[ProofReview] Action=PRIORITY_CHANGED ProofId={ProofId} ActorId={ActorId} IsPriority={IsPriority} ExpectedVersion={ExpectedVersion} NewVersion={NewVersion} NoOp={NoOp} Result=SUCCESS",
                request.ProofId, request.ActorUserId, request.IsPriority, expectedVersion, result.NewVersion, result.IsNoOp);
        }
        catch (TransferProofStateConflictException)
        {
            throw;
        }
        catch (NotFoundException)
        {
            throw;
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        var latest = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");

        return TransferProofReviewStateMapper.MapToStateDto(latest, request.ActorUserId, isAdmin: true, isConsultant: false, _clock.UtcNow);
    }

    public async Task<TransferProofReviewDetailDto> Handle(OpenTransferProofReviewCommand request, CancellationToken cancellationToken)
    {
        EnsureStaff(request.ActorUserId, request.IsAdmin, request.IsConsultant);
        if (request.OpenRequestId == Guid.Empty)
        {
            throw new BadRequestException("Thiếu mã yêu cầu mở hồ sơ hợp lệ (openRequestId phải là UUID khác rỗng).");
        }

        var proof = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken);
        if (proof == null)
        {
            throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");
        }

        var trade = _unitOfWork.TradeTransactions != null
            ? await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(proof.AuctionId, cancellationToken)
            : null;
        TransferProofReviewStateMapper.EnsureNoConflictOfInterest(
            request.ActorUserId,
            trade,
            proof,
            "mở xử lý hồ sơ bằng chứng");

        var actor = await _unitOfWork.Users.GetByIdAsync(request.ActorUserId, cancellationToken);
        var actorName = TransferProofReviewStateMapper.ResolveDisplayName(actor, request.ActorUserId);
        var nowUtc = _clock.UtcNow;

        // Audit lỗi phải propagate lỗi, tuyệt đối không báo đã ghi thành công
        var created = await _unitOfWork.TransferProofReviews.TryAppendOpenedEventAsync(
            proof.Id,
            request.ActorUserId,
            actorName,
            request.OpenRequestId,
            proof.Version,
            proof.ProofStatus,
            proof.AssignedToUserId,
            nowUtc,
            cancellationToken);

        _logger.LogInformation(
            "[ProofReview] Action=OPENED ProofId={ProofId} ActorId={ActorId} OpenRequestId={OpenRequestId} Version={Version} Created={Created}",
            proof.Id, request.ActorUserId, request.OpenRequestId, proof.Version, created);

        var (events, totalEvents) = await _unitOfWork.TransferProofReviews.GetEventsPagedAsync(proof.Id, 1, 20, cancellationToken);

        return TransferProofReviewStateMapper.MapToDetailDto(
            proof,
            trade,
            events,
            totalEvents,
            eventsPageIndex: 1,
            eventsPageSize: 20,
            request.ActorUserId,
            request.IsAdmin,
            request.IsConsultant,
            _clock.UtcNow);
    }

    private async Task ThrowFreshStaffConflictAsync(
        Guid proofId,
        Guid actorUserId,
        bool isAdmin,
        bool isConsultant,
        string message,
        CancellationToken cancellationToken)
    {
        var fresh = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(proofId, cancellationToken);
        if (fresh == null)
        {
            throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{proofId}'.");
        }

        var latestState = TransferProofReviewStateMapper.MapToStateDto(
            fresh,
            actorUserId,
            isAdmin,
            isConsultant,
            _clock.UtcNow);

        throw new TransferProofStateConflictException(message, latestState);
    }

    private static void EnsureStaff(Guid actorUserId, bool isAdmin, bool isConsultant)
    {
        if (actorUserId == Guid.Empty)
        {
            throw new UnauthorizedException("Vui lòng đăng nhập để thực hiện thao tác này.");
        }

        if (!isAdmin && !isConsultant)
        {
            throw new ForbiddenAccessException("Chỉ ADMIN hoặc CONSULTANT mới có quyền truy cập hàng đợi duyệt hồ sơ.");
        }
    }

    private static void EnsureAdmin(Guid actorUserId, bool isAdmin)
    {
        if (actorUserId == Guid.Empty)
        {
            throw new UnauthorizedException("Vui lòng đăng nhập để thực hiện thao tác này.");
        }

        if (!isAdmin)
        {
            throw new ForbiddenAccessException("Chỉ Quản trị viên (ADMIN) mới có quyền thực hiện thao tác này.");
        }
    }

    private static long ValidateExpectedVersion(long? expectedVersion)
    {
        if (!expectedVersion.HasValue || expectedVersion.Value < 1)
        {
            throw new BadRequestException("Thiếu hoặc sai phiên bản hồ sơ (expectedVersion bắt buộc phải >= 1).");
        }

        return expectedVersion.Value;
    }

    private static string ValidateRequiredReason(string? reason, string fieldLabel)
    {
        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new BadRequestException($"{fieldLabel} là bắt buộc (1–500 ký tự).");
        }

        if (trimmed.Length > 500)
        {
            throw new BadRequestException($"{fieldLabel} không được vượt quá 500 ký tự.");
        }

        return trimmed;
    }
}
