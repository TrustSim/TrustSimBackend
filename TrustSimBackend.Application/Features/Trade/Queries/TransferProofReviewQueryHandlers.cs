using MediatR;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Helpers;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Queries;

/// <summary>
/// Handler truy vấn hàng đợi 4 view (lọc tại DB), chi tiết hồ sơ (kể cả terminal, không ghi OPENED) và timeline phân trang.
/// </summary>
public class TransferProofReviewQueryHandlers :
    IRequestHandler<GetTransferProofReviewQueueQuery, TransferProofQueueResponseDto>,
    IRequestHandler<GetTransferProofReviewDetailQuery, TransferProofReviewDetailDto>,
    IRequestHandler<GetTransferProofReviewEventsQuery, TransferProofEventsResponseDto>
{
    private const int MaxKeywordLength = 200;

    private readonly IUnitOfWork _unitOfWork;
    private readonly ISystemClock _clock;
    private readonly QueryLimitSettings _queryLimits;

    public TransferProofReviewQueryHandlers(
        IUnitOfWork unitOfWork,
        ISystemClock clock,
        IOptions<QueryLimitSettings> queryLimitsOptions)
    {
        _unitOfWork = unitOfWork;
        _clock = clock;
        _queryLimits = queryLimitsOptions.Value;
    }

    public async Task<TransferProofQueueResponseDto> Handle(
        GetTransferProofReviewQueueQuery request,
        CancellationToken cancellationToken)
    {
        if (request.CurrentUserId == Guid.Empty)
        {
            throw new UnauthorizedException("Vui lòng đăng nhập.");
        }

        if (!request.IsAdmin && !request.IsConsultant)
        {
            throw new ForbiddenAccessException("Chỉ ADMIN hoặc CONSULTANT mới có quyền xem hàng đợi duyệt hồ sơ.");
        }

        var view = ParseQueueView(request.View);
        ValidatePaging(request.PageIndex, request.PageSize);

        var cleanKeyword = request.Keyword?.Trim();
        if (!string.IsNullOrEmpty(cleanKeyword) && cleanKeyword.Length > MaxKeywordLength)
        {
            throw new BadRequestException($"Từ khóa tìm kiếm không được vượt quá {MaxKeywordLength} ký tự.");
        }

        // Capture một mốc now duy nhất cho cả filter OVERDUE, tính isOverdue và serverTimeUtc
        var serverNowUtc = _clock.UtcNow;

        var (rows, totalCount) = await _unitOfWork.TransferProofReviews.GetQueuePagedAsync(
            new TransferProofQueueQuery(
                View: view,
                CurrentUserId: request.CurrentUserId,
                ServerNowUtc: serverNowUtc,
                PageIndex: request.PageIndex,
                PageSize: request.PageSize,
                AuctionId: request.AuctionId,
                Keyword: cleanKeyword,
                SortBy: request.SortBy?.Trim(),
                SortOrder: request.SortOrder?.Trim()),
            cancellationToken);

        var items = rows.Select(r =>
        {
            var assigneeDisplayName = r.AssignedToUserId.HasValue
                ? TransferProofReviewStateMapper.ResolveDisplayName(r.AssignedToFullName, r.AssignedToUserName, r.AssignedToUserId)
                : null;
            var submitterDisplayName = TransferProofReviewStateMapper.ResolveDisplayName(
                r.SubmitterFullName, r.SubmitterUserName, r.SubmittedByUserId);
            var updatedAt = r.UpdatedDate != default ? r.UpdatedDate : r.CreatedDate;
            var capabilities = TransferProofReviewStateMapper.ComputeCapabilities(
                r.ProofStatus,
                r.AssignedToUserId,
                request.CurrentUserId,
                request.IsAdmin,
                request.IsConsultant);

            return new TransferProofQueueItemDto(
                ProofId: r.ProofId,
                AuctionId: r.AuctionId,
                TradeId: r.TradeId,
                TradeTransactionCode: r.TradeTransactionCode,
                AuctionCode: r.AuctionCode,
                SimPhoneNumber: r.SimPhoneNumber,
                ProofType: r.ProofType.ToString(),
                ProofStatus: r.ProofStatus.ToString(),
                Version: r.Version,
                CreatedAt: r.CreatedDate,
                UpdatedAt: updatedAt,
                AssignedToUserId: r.AssignedToUserId,
                AssignedToDisplayName: assigneeDisplayName,
                ClaimedAt: r.ClaimedAt,
                ReviewDueAt: r.ReviewDueAt,
                IsPriority: r.IsPriority,
                PriorityReason: r.PriorityReason,
                PrioritySetAt: r.PrioritySetAt,
                IsOverdue: TransferProofReviewStateMapper.IsOverdue(r.ProofStatus, r.ReviewDueAt, serverNowUtc),
                ImageCount: r.ImageCount,
                Description: r.Description,
                SubmittedByUserId: r.SubmittedByUserId,
                SubmitterDisplayName: submitterDisplayName,
                ServerTimeUtc: serverNowUtc,
                Capabilities: capabilities);
        }).ToList();

        var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)request.PageSize);

        return new TransferProofQueueResponseDto(
            View: view.ToString(),
            PageIndex: request.PageIndex,
            PageSize: request.PageSize,
            TotalCount: totalCount,
            TotalPages: totalPages,
            ServerTimeUtc: serverNowUtc,
            Items: items);
    }

    public async Task<TransferProofReviewDetailDto> Handle(
        GetTransferProofReviewDetailQuery request,
        CancellationToken cancellationToken)
    {
        if (request.CurrentUserId == Guid.Empty)
        {
            throw new UnauthorizedException("Vui lòng đăng nhập.");
        }

        if (!request.IsAdmin && !request.IsConsultant)
        {
            throw new ForbiddenAccessException("Chỉ ADMIN hoặc CONSULTANT mới có quyền xem chi tiết hồ sơ duyệt.");
        }

        ValidatePaging(request.EventsPageIndex, request.EventsPageSize);

        var proof = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken);
        if (proof == null)
        {
            throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");
        }

        // GET thuần đọc — tuyệt đối không ghi sự kiện OPENED
        var trade = await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(proof.AuctionId, cancellationToken);
        var (events, totalEvents) = await _unitOfWork.TransferProofReviews.GetEventsPagedAsync(
            proof.Id,
            request.EventsPageIndex,
            request.EventsPageSize,
            cancellationToken);

        return TransferProofReviewStateMapper.MapToDetailDto(
            proof,
            trade,
            events,
            totalEvents,
            request.EventsPageIndex,
            request.EventsPageSize,
            request.CurrentUserId,
            request.IsAdmin,
            request.IsConsultant,
            _clock.UtcNow);
    }

    public async Task<TransferProofEventsResponseDto> Handle(
        GetTransferProofReviewEventsQuery request,
        CancellationToken cancellationToken)
    {
        ValidatePaging(request.PageIndex, request.PageSize);

        var proof = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(request.ProofId, cancellationToken);
        if (proof == null)
        {
            throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.ProofId}'.");
        }

        var (events, totalCount) = await _unitOfWork.TransferProofReviews.GetEventsPagedAsync(
            request.ProofId,
            request.PageIndex,
            request.PageSize,
            cancellationToken);

        var items = events.Select(TransferProofReviewStateMapper.MapToEventDto).ToList();
        var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)request.PageSize);

        return new TransferProofEventsResponseDto(
            ProofId: request.ProofId,
            PageIndex: request.PageIndex,
            PageSize: request.PageSize,
            TotalCount: totalCount,
            TotalPages: totalPages,
            ServerTimeUtc: _clock.UtcNow,
            Items: items);
    }

    private static TransferProofQueueView ParseQueueView(string? view)
    {
        if (string.IsNullOrWhiteSpace(view))
        {
            return TransferProofQueueView.UNASSIGNED;
        }

        if (Enum.TryParse<TransferProofQueueView>(view.Trim(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(typeof(TransferProofQueueView), parsed))
        {
            return parsed;
        }

        throw new BadRequestException($"Bộ lọc view '{view}' không hợp lệ. Các giá trị hợp lệ: UNASSIGNED, MINE, OVERDUE, PRIORITY.");
    }

    private void ValidatePaging(int pageIndex, int pageSize)
    {
        if (pageIndex < 1)
        {
            throw new BadRequestException("pageIndex phải lớn hơn hoặc bằng 1.");
        }

        if (pageSize < 1 || pageSize > _queryLimits.MaxPageSize)
        {
            throw new BadRequestException($"pageSize phải nằm trong khoảng từ 1 đến {_queryLimits.MaxPageSize} (mặc định {_queryLimits.DefaultPageSize}).");
        }
    }
}
