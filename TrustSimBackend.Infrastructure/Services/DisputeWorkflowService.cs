using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Services;

public class DisputeWorkflowService(TrustSimDbContext db, ICurrentUserService user,
    ISystemClock clock, IOptions<DisputeReviewSettings> options) : IDisputeWorkflow
{
    private static readonly SemaphoreSlim TestGate = new(1, 1);
    private static readonly string[] Categories = ["MISREPRESENTATION", "TRANSFER_DELAY", "SUSPECTED_FRAUD", "AFTERCARE", "OTHER"];
    private Guid Actor => user.IsAuthenticated && user.UserId is { } id && id != Guid.Empty
        ? id : throw new UnauthorizedException("Vui lòng đăng nhập.");
    private bool Admin => string.Equals(user.Role, "ADMIN", StringComparison.OrdinalIgnoreCase);
    private bool Staff => Admin || string.Equals(user.Role, "CONSULTANT", StringComparison.OrdinalIgnoreCase);
    private DateTime Now => clock.UtcNow;
    private static bool Active(DisputeTicket t) => t.Status is DisputeStatus.OPEN or DisputeStatus.INVESTIGATING;
    private bool Party(TradeTransaction t) => t.BuyerId == Actor || t.SellerId == Actor;
    private bool Internal(TradeTransaction t) => Staff && !Party(t);
    private void RequireStaff(TradeTransaction? t = null)
    {
        _ = Actor;
        if (!Staff || (t != null && Party(t))) throw new ForbiddenAccessException("Bạn không có quyền xử lý hồ sơ này.");
    }
    private static string Text(string? value, int min, int max, string name)
    {
        var s = value?.Trim() ?? "";
        if (s.Length < min || s.Length > max) throw new BadRequestException($"{name} cần từ {min} đến {max} ký tự.");
        return s;
    }
    private static void Paging(int page, int size)
    {
        if (page < 1 || size < 1 || size > 100) throw new BadRequestException("Phân trang không hợp lệ (tối đa 100 mục).");
    }
    private async Task<TradeTransaction> Trade(Guid id, CancellationToken ct) =>
        await db.TradeTransactions.SingleOrDefaultAsync(x => x.Id == id, ct)
        ?? throw new NotFoundException("Không tìm thấy giao dịch.");
    private IQueryable<DisputeTicket> Tickets => db.DisputeTickets.Include(x => x.TradeTransaction)
        .Include(x => x.AssignedToUser).ThenInclude(x => x!.UserProfile);
    private async Task<DisputeTicket> Ticket(Guid id, CancellationToken ct) =>
        await Tickets.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Không tìm thấy hồ sơ.");
    private void ReadPermission(DisputeTicket t, bool staffOnly)
    {
        if (staffOnly) RequireStaff(t.TradeTransaction!);
        else if (!Party(t.TradeTransaction!) && !Staff) throw new NotFoundException("Không tìm thấy hồ sơ.");
    }
    private string? EligibilityReason(TradeTransaction t)
    {
        if (t.TradeTransactionStatus == TradeTransactionStatus.PendingTransfer) return null;
        if (t.TradeTransactionStatus == TradeTransactionStatus.Completed && t.CompletedAt.HasValue
            && t.CompletedAt.Value <= Now && Now <= t.CompletedAt.Value.AddDays(options.Value.AftercareDays)) return null;
        return $"Chỉ tiếp nhận khi đang bàn giao hoặc trong {options.Value.AftercareDays} ngày sau khi hoàn tất giao dịch.";
    }
    public async Task<DisputeEligibilityDto> EligibilityAsync(Guid tradeId, CancellationToken ct)
    {
        var t = await Trade(tradeId, ct);
        if (!Party(t)) throw new NotFoundException("Không tìm thấy giao dịch.");
        var existing = await db.DisputeTickets.Where(x => x.TradeTransactionId == tradeId).OrderByDescending(x => x.CreatedDate)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        return new(existing == null && EligibilityReason(t) == null,
            existing.HasValue ? "Giao dịch đã có hồ sơ phản ánh. Vui lòng theo dõi hồ sơ hiện có." : EligibilityReason(t),
            existing, await db.TradeDisputeHolds.AnyAsync(x => x.TradeId == tradeId && x.ReleasedAtUtc == null, ct));
    }
    public async Task<Guid?> FindActiveHoldTicketAsync(Guid tradeId, CancellationToken ct)
    {
        RequireStaff(await Trade(tradeId, ct));
        return await db.TradeDisputeHolds.AsNoTracking()
            .Where(x => x.TradeId == tradeId && x.ReleasedAtUtc == null)
            .OrderByDescending(x => x.HeldAtUtc).Select(x => (Guid?)x.TicketId).FirstOrDefaultAsync(ct);
    }

    private async Task<T> Locked<T>(Guid tradeId, Func<Task<T>> action, CancellationToken ct)
        => await db.Database.CreateExecutionStrategy().ExecuteAsync(() => LockedCore(tradeId, action, ct));

    private async Task<T> LockedCore<T>(Guid tradeId, Func<Task<T>> action, CancellationToken ct)
    {
        var relational = db.Database.IsRelational();
        if (!relational) await TestGate.WaitAsync(ct);
        await using var tx = relational ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await db.LockDisputeTradeAsync(tradeId, ct);
            db.ChangeTracker.Clear();
            var result = await action();
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return result;
        }
        catch
        {
            if (tx != null) await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw;
        }
        finally { if (!relational) TestGate.Release(); }
    }
    public async Task<DisputeViewDto> CreateAsync(DisputeCreateRequest r, CancellationToken ct)
    {
        var actor = Actor;
        var initial = await Trade(r.TradeTransactionId, ct);
        if (!Party(initial)) throw new ForbiddenAccessException("Chỉ người mua hoặc người bán của giao dịch được gửi phản ánh.");
        var reason = Text(r.Reason, 10, 1000, "Nội dung phản ánh");
        if (!Categories.Contains(r.Category)) throw new BadRequestException("Loại phản ánh không hợp lệ.");
        if (!r.CreateRequestId.HasValue || r.CreateRequestId == Guid.Empty) throw new BadRequestException("Cần createRequestId hợp lệ để tránh gửi trùng.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        { r.TradeTransactionId, reason, r.Category, Assets = (r.AssetIds ?? []).OrderBy(x => x).ToArray() }))));
        return await Locked(r.TradeTransactionId, async () =>
        {
            var trade = await Trade(r.TradeTransactionId, ct);
            if (!Party(trade)) throw new ForbiddenAccessException("Bạn không thuộc giao dịch.");
            var replay = await Tickets.SingleOrDefaultAsync(x => x.ComplainantId == actor && x.CreateRequestId == r.CreateRequestId, ct);
            if (replay != null)
            {
                if (replay.CreateRequestHash != hash) throw new DisputeStateConflictException("Mã yêu cầu đã dùng cho nội dung khác.", await Map(replay, ct));
                return await Map(replay, ct);
            }
            var existing = await Tickets.Where(x => x.TradeTransactionId == trade.Id).OrderByDescending(x => x.CreatedDate).FirstOrDefaultAsync(ct);
            if (existing != null) throw new DisputeStateConflictException("Giao dịch đã có hồ sơ phản ánh.", await Map(existing, ct), "DISPUTE_ALREADY_EXISTS");
            if (EligibilityReason(trade) is { } invalid) throw new BadRequestException(invalid);
            var t = new DisputeTicket { Id = Guid.NewGuid(), TradeTransactionId = trade.Id, TradeTransaction = trade,
                ComplainantId = actor, Reason = reason, Category = r.Category, CreatedDate = Now, UpdatedDate = Now,
                CreateRequestId = r.CreateRequestId, CreateRequestHash = hash, CreatedBy = actor.ToString() };
            db.DisputeTickets.Add(t);
            await Attach(t, r.AssetIds ?? [], null, ct);
            await Event(t, "CREATED", false, null, null, ct);
            TradeDisputeHold? hold = null;
            if (trade.TradeTransactionStatus == TradeTransactionStatus.PendingTransfer)
            {
                hold = new() { Id = Guid.NewGuid(), TradeId = trade.Id, TicketId = t.Id, HeldAtUtc = Now,
                    TransferSecondsRemaining = trade.TransferDeadline.HasValue ? Math.Max(3600, (trade.TransferDeadline.Value - Now).TotalSeconds) : null,
                    LiquidationSecondsRemaining = trade.LiquidationDeadline.HasValue ? Math.Max(3600, (trade.LiquidationDeadline.Value - Now).TotalSeconds) : null };
                db.TradeDisputeHolds.Add(hold);
                await Event(t, "HOLD_CREATED", false, "Tạm dừng xử lý giao dịch trong khi xem xét phản ánh.", null, ct);
            }
            Outbox(t, "CREATED");
            var dto = await Map(t, ct);
            if (hold != null) dto.Hold = HoldDto(hold, t);
            return dto;
        }, ct);
    }
    public async Task<DisputeViewDto> DetailAsync(Guid id, bool staffOnly, CancellationToken ct)
    {
        var t = await Ticket(id, ct); ReadPermission(t, staffOnly);
        var result = await Map(t, ct);
        result.Proofs = await db.DisputeAssets.Where(x => x.TicketId == id).OrderBy(x => x.UploadedAtUtc).ThenBy(x => x.Id)
            .Select(x => new DisputeEvidenceDto(x.Id, x.UploadedByUserId, x.UploadedAtUtc, x.FileName,
                x.ContentType, x.Content.Length, x.Description, "/api/Disputes/" + id + "/proofs/" + x.Id + "/content")).ToListAsync(ct);
        if (Active(t))
        {
            var payload = await db.DisputeOutboxMessages.AsNoTracking()
                .Where(x => x.TicketId == id && x.Action == "EVIDENCE_REQUESTED")
                .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
                .Select(x => x.PayloadJson).FirstOrDefaultAsync(ct);
            if (payload != null && JsonSerializer.Deserialize<DisputeEvidenceRequestDto>(payload) is { } requested)
            {
                var trade = t.TradeTransaction!;
                var responses = await db.DisputeEvents.AsNoTracking()
                    .Where(x => x.TicketId == id && x.Action == "EVIDENCE_ADDED" && x.TicketVersion > requested.RequestedAtVersion)
                    .Select(x => x.ActorUserId).Distinct().ToListAsync(ct);
                var answered = (requested.Party == "SELLER" || responses.Contains(trade.BuyerId))
                    && (requested.Party == "BUYER" || responses.Contains(trade.SellerId));
                result.EvidenceRequest = requested with { IsAnswered = answered };
            }
        }
        return result;
    }
    private DisputeHoldDto HoldDto(TradeDisputeHold h, DisputeTicket t) => new(h.Id, h.TicketId, h.TradeId, h.Version,
        h.HeldAtUtc, h.ReleasedAtUtc == null, Admin && !Party(t.TradeTransaction!) && !Active(t)
        && t.Status != DisputeStatus.RESOLVED_FAVOR_BUYER && h.ReleasedAtUtc == null, h.ReleaseReason);
    private async Task<DisputeViewDto> Map(DisputeTicket t, CancellationToken ct)
    {
        var trade = t.TradeTransaction!;
        var staff = Internal(trade); var assigned = t.AssignedToUserId == Actor;
        var hold = await db.TradeDisputeHolds.AsNoTracking().Where(x => x.TicketId == t.Id).OrderByDescending(x => x.HeldAtUtc).FirstOrDefaultAsync(ct);
        var settlement = await db.DisputeFinancialSettlements.AsNoTracking().SingleOrDefaultAsync(x => x.TicketId == t.Id, ct);
        var financialStatus = settlement != null ? "COMPLETED" : Active(t) ? "PENDING_REVIEW"
            : hold?.ReleasedAtUtc == null && hold != null
                ? t.Status == DisputeStatus.REJECTED ? "AWAITING_TRADE_RESUME" : "PENDING_ADMIN_ACTION" : "NOT_APPLICABLE";
        return new() { Id = t.Id, TradeTransactionId = t.TradeTransactionId, TradeTransactionCode = trade.TradeTransactionCode,
            ComplainantId = t.ComplainantId, Reason = t.Reason, Category = t.Category, Status = t.Status.ToString(),
            Version = t.Version, CreatedDate = t.CreatedDate, UpdatedAt = t.UpdatedDate == default ? t.CreatedDate : t.UpdatedDate,
            AssignedToUserId = staff ? t.AssignedToUserId : null,
            AssignedToDisplayName = staff ? t.AssignedToUser?.UserProfile?.FullName ?? t.AssignedToUser?.UserName : null,
            ClaimedAt = staff ? t.ClaimedAt : null, ReviewDueAt = staff ? t.ReviewDueAt : null,
            IsPriority = staff && t.IsPriority, PriorityReason = staff ? t.PriorityReason : null,
            IsOverdue = staff && Active(t) && t.ReviewDueAt < Now, ResolvedAt = t.ResolvedAt,
            AdminResolutionNotes = t.AdminResolutionNotes, ServerTimeUtc = Now, Hold = hold == null ? null : HoldDto(hold, t),
            Resolution = new(!Active(t), t.Status.ToString(), t.AdminResolutionNotes, t.ResolvedAt, financialStatus,
                settlement == null ? null : DisputeFinancialMapping.Map(settlement)),
            Capabilities = new(staff && t.Status == DisputeStatus.OPEN && t.AssignedToUserId == null,
                staff && assigned && t.Status == DisputeStatus.INVESTIGATING,
                staff && Admin && Active(t) && t.AssignedToUserId.HasValue,
                staff && Admin && Active(t) && t.AssignedToUserId.HasValue,
                staff && Admin && Active(t), staff && assigned && Active(t), Party(trade) && Active(t)) };
    }
    public async Task<PagedResult<DisputeViewDto>> ListAsync(DisputeQueryFilter f, string? view, bool staffOnly, CancellationToken ct)
    {
        Paging(f.PageIndex, f.PageSize); _ = Actor;
        var q = Tickets.AsNoTracking();
        if (staffOnly) { RequireStaff(); q = q.Where(x => x.TradeTransaction!.BuyerId != Actor && x.TradeTransaction.SellerId != Actor); }
        else q = q.Where(x => x.TradeTransaction!.BuyerId == Actor || x.TradeTransaction.SellerId == Actor);
        if (view == "SETTLEMENT")
        {
            if (!staffOnly || !Admin) throw new ForbiddenAccessException("Chỉ quản trị viên được xem hồ sơ chờ xử lý ký quỹ.");
            q = q.Where(x => (x.Status == DisputeStatus.RESOLVED_FAVOR_BUYER || x.Status == DisputeStatus.RESOLVED_FAVOR_SELLER)
                && db.TradeDisputeHolds.Any(h => h.TicketId == x.Id && h.ReleasedAtUtc == null));
        }
        else if (view != null)
        {
            q = q.Where(x => x.Status == DisputeStatus.OPEN || x.Status == DisputeStatus.INVESTIGATING);
            q = view switch { "UNASSIGNED" => q.Where(x => x.AssignedToUserId == null), "MINE" => q.Where(x => x.AssignedToUserId == Actor),
                "OVERDUE" => q.Where(x => x.ReviewDueAt < Now), "PRIORITY" => q.Where(x => x.IsPriority),
                "ALL" => q, _ => throw new BadRequestException("Bộ lọc không hợp lệ.") };
        }
        if (f.Status.HasValue) q = q.Where(x => x.Status == f.Status);
        if (f.Category != null)
        {
            if (!Categories.Contains(f.Category)) throw new BadRequestException("Loại phản ánh không hợp lệ.");
            q = q.Where(x => x.Category == f.Category);
        }
        if (f.TradeId.HasValue) q = q.Where(x => x.TradeTransactionId == f.TradeId);
        if (!string.IsNullOrWhiteSpace(f.Keyword))
        {
            var kw = Text(f.Keyword, 1, 200, "Từ khóa");
            q = q.Where(x => x.Reason.Contains(kw) || x.TradeTransaction!.TradeTransactionCode.Contains(kw));
        }
        if (f.FromDate.HasValue) q = q.Where(x => x.CreatedDate >= f.FromDate);
        if (f.ToDate.HasValue) q = q.Where(x => x.CreatedDate <= f.ToDate);
        var count = await q.CountAsync(ct);
        var asc = f.SortOrder == SortOrder.Asc;
        var ordered = f.SortBy switch
        {
            DisputeTicketSortBy.CreatedDate => asc
                ? q.OrderBy(x => x.CreatedDate).ThenBy(x => x.Id)
                : q.OrderByDescending(x => x.CreatedDate).ThenByDescending(x => x.Id),
            DisputeTicketSortBy.Status => asc
                ? q.OrderBy(x => x.Status).ThenByDescending(x => x.CreatedDate).ThenBy(x => x.Id)
                : q.OrderByDescending(x => x.Status).ThenByDescending(x => x.CreatedDate).ThenByDescending(x => x.Id),
            DisputeTicketSortBy.TradeTransactionId => asc
                ? q.OrderBy(x => x.TradeTransaction!.TradeTransactionCode).ThenBy(x => x.Id)
                : q.OrderByDescending(x => x.TradeTransaction!.TradeTransactionCode).ThenByDescending(x => x.Id),
            DisputeTicketSortBy.ReviewDueAt => asc
                ? q.OrderBy(x => x.ReviewDueAt == null).ThenBy(x => x.ReviewDueAt).ThenBy(x => x.CreatedDate).ThenBy(x => x.Id)
                : q.OrderBy(x => x.ReviewDueAt == null).ThenByDescending(x => x.ReviewDueAt).ThenByDescending(x => x.CreatedDate).ThenByDescending(x => x.Id),
            DisputeTicketSortBy.UpdatedAt => asc
                ? q.OrderBy(x => x.UpdatedDate).ThenBy(x => x.Id)
                : q.OrderByDescending(x => x.UpdatedDate).ThenByDescending(x => x.Id),
            _ => q.OrderByDescending(x => x.IsPriority).ThenBy(x => x.ReviewDueAt == null).ThenBy(x => x.ReviewDueAt)
                .ThenBy(x => x.CreatedDate).ThenBy(x => x.Id)
        };
        var rows = await ordered.Skip(checked((f.PageIndex - 1) * f.PageSize)).Take(f.PageSize).ToListAsync(ct);
        var items = new List<DisputeViewDto>();
        foreach (var row in rows) items.Add(await Map(row, ct));
        return new(items, count, f.PageIndex, f.PageSize);
    }
    public async Task<PagedResult<DisputeEventDto>> EventsAsync(Guid id, bool staffOnly, int pageIndex, int pageSize, CancellationToken ct)
    {
        Paging(pageIndex, pageSize);
        var t = await Ticket(id, ct); ReadPermission(t, staffOnly);
        var staff = Internal(t.TradeTransaction!);
        var q = db.DisputeEvents.AsNoTracking().Where(x => x.TicketId == id && (staff || !x.IsInternal));
        var count = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id)
            .Skip(checked((pageIndex - 1) * pageSize)).Take(pageSize)
            .Select(x => new DisputeEventDto(x.Id, x.Action, x.Reason, x.OccurredAtUtc, x.TicketVersion,
                staff ? x.ActorDisplayName : null, x.IsInternal, x.FromStatus, x.ToStatus,
                staff ? x.FromAssigneeId : null, staff ? x.ToAssigneeId : null,
                staff ? x.OldReviewDueAt : null, staff ? x.NewReviewDueAt : null)).ToListAsync(ct);
        return new(rows, count, pageIndex, pageSize);
    }
    public async Task<DisputeViewDto> MutateAsync(Guid id, string action, DisputeMutationRequest r, CancellationToken ct)
    {
        var initial = await Ticket(id, ct);
        if (action == "proofs") { if (!Party(initial.TradeTransaction!)) throw new ForbiddenAccessException("Chỉ hai bên của giao dịch được bổ sung bằng chứng."); }
        else RequireStaff(initial.TradeTransaction!);
        return await Locked(initial.TradeTransactionId, async () =>
        {
            var t = await Ticket(id, ct);
            if (action != "proofs") RequireStaff(t.TradeTransaction!);
            else if (!Party(t.TradeTransaction!)) throw new ForbiddenAccessException("Bạn không thuộc giao dịch.");
            if (action == "open")
            {
                if (r.RequestId is null || r.RequestId == Guid.Empty) throw new BadRequestException("Cần openRequestId hợp lệ.");
                if (!await db.DisputeEvents.AnyAsync(x => x.TicketId == id && x.ActorUserId == Actor && x.Action == "OPENED" && x.RequestId == r.RequestId, ct))
                    await Event(t, "OPENED", true, null, r.RequestId, ct);
                return await Map(t, ct);
            }
            if (r.ExpectedVersion is null or < 1) throw new BadRequestException("expectedVersion bắt buộc và phải >= 1.");
            if (r.RequestId.HasValue && (action is "proofs" or "notes"))
            {
                var replay = await db.DisputeEvents.SingleOrDefaultAsync(x => x.TicketId == id && x.ActorUserId == Actor
                    && x.RequestId == r.RequestId && x.Action == (action == "proofs" ? "EVIDENCE_ADDED" : "NOTE_ADDED"), ct);
                if (replay != null)
                {
                    if (action == "notes" && replay.Reason != r.Reason?.Trim())
                        throw new DisputeStateConflictException("Mã yêu cầu đã dùng cho nội dung khác.", await Map(t, ct));
                    if (action == "proofs" && (r.AssetIds == null || r.AssetIds.Count == 0 || await db.DisputeAssets.CountAsync(
                        x => r.AssetIds.Contains(x.Id) && x.TicketId == id && x.UploadedByUserId == Actor, ct) != r.AssetIds.Distinct().Count()))
                        throw new DisputeStateConflictException("Mã yêu cầu bổ sung ảnh đã được dùng.", await Map(t, ct));
                    return await Map(t, ct);
                }
            }
            if (!Active(t) || t.Version != r.ExpectedVersion)
                throw new DisputeStateConflictException("Hồ sơ đã thay đổi. Vui lòng tải lại trước khi thao tác.", await Map(t, ct));
            var from = t.Status.ToString(); var oldAssignee = t.AssignedToUserId; var oldDue = t.ReviewDueAt;
            string eventName; string? reason = null;
            DisputeEvidenceRequestDto? evidenceRequest = null;
            if (action is "reassign" or "unassign" or "priority")
            {
                if (!Admin) throw new ForbiddenAccessException("Chỉ quản trị viên được điều phối hồ sơ.");
                reason = Text(r.Reason, 1, 500, "Lý do");
            }
            switch (action)
            {
                case "claim":
                    if (t.Status != DisputeStatus.OPEN || t.AssignedToUserId.HasValue)
                        throw new DisputeStateConflictException("Hồ sơ đã có người nhận xử lý.", await Map(t, ct));
                    var current = await db.UserAccounts.SingleAsync(x => x.Id == Actor, ct);
                    if (!current.IsActive || current.IsDeleted) throw new ForbiddenAccessException("Tài khoản không hoạt động.");
                    t.AssignedToUserId = Actor; t.AssignedToUser = current; t.ClaimedAt = Now;
                    t.ReviewDueAt = Now.AddHours(options.Value.SlaHours); t.Status = DisputeStatus.INVESTIGATING;
                    eventName = "CLAIMED"; break;
                case "reassign":
                    if (!t.AssignedToUserId.HasValue || r.AssigneeUserId == t.AssignedToUserId || !r.AssigneeUserId.HasValue)
                        throw new DisputeStateConflictException("Không thể chuyển người xử lý theo trạng thái hiện tại.", await Map(t, ct));
                    var target = await db.UserAccounts.SingleOrDefaultAsync(x => x.Id == r.AssigneeUserId, ct);
                    if (target == null || !target.IsActive || target.IsDeleted || target.Role is not (UserRole.ADMIN or UserRole.CONSULTANT)
                        || target.Id == t.TradeTransaction!.BuyerId || target.Id == t.TradeTransaction.SellerId)
                        throw new BadRequestException("Người nhận không hợp lệ hoặc có liên quan đến giao dịch.");
                    if (r.ReviewDueAt.HasValue && (r.ReviewDueAt.Value.Kind == DateTimeKind.Unspecified || r.ReviewDueAt.Value.ToUniversalTime() <= Now))
                        throw new BadRequestException("Deadline cần UTC và nằm trong tương lai.");
                    t.AssignedToUserId = target.Id; t.AssignedToUser = target; t.ClaimedAt = Now;
                    if (r.ReviewDueAt.HasValue) t.ReviewDueAt = r.ReviewDueAt.Value.ToUniversalTime();
                    eventName = "REASSIGNED"; break;
                case "unassign":
                    if (!t.AssignedToUserId.HasValue) throw new DisputeStateConflictException("Hồ sơ chưa được phân công.", await Map(t, ct));
                    t.AssignedToUserId = null; t.AssignedToUser = null; t.ClaimedAt = null; t.ReviewDueAt = null;
                    t.Status = DisputeStatus.OPEN; eventName = "UNASSIGNED"; break;
                case "priority":
                    if (t.IsPriority == r.IsPriority) return await Map(t, ct);
                    t.IsPriority = r.IsPriority; t.PriorityReason = reason; eventName = "PRIORITY_CHANGED"; break;
                case "notes":
                    if (t.AssignedToUserId != Actor) throw new ForbiddenAccessException("Chỉ người phụ trách được ghi chú nội bộ.");
                    reason = Text(r.Reason, 1, 2000, "Ghi chú"); eventName = "NOTE_ADDED"; break;
                case "proofs":
                    if (r.AssetIds == null || r.AssetIds.Count == 0) throw new BadRequestException("Cần ít nhất một ảnh.");
                    if (r.RequestId is null || r.RequestId == Guid.Empty) throw new BadRequestException("Cần requestId.");
                    await Attach(t, r.AssetIds, r.Reason, ct); eventName = "EVIDENCE_ADDED"; break;
                case "request-evidence":
                    if (t.Status != DisputeStatus.INVESTIGATING || t.AssignedToUserId != Actor)
                        throw new ForbiddenAccessException("Chỉ người đang phụ trách được yêu cầu bổ sung bằng chứng.");
                    if (r.EvidenceParty is not ("BUYER" or "SELLER" or "BOTH"))
                        throw new BadRequestException("Chọn bên cần bổ sung bằng chứng.");
                    if (r.EvidenceDueAt is not { Kind: DateTimeKind.Utc } dueAt || dueAt <= Now)
                        throw new BadRequestException("Hạn bổ sung phải ở tương lai.");
                    reason = Text(r.Reason, 10, 1000, "Yêu cầu bổ sung");
                    evidenceRequest = new(r.EvidenceParty, reason, dueAt, t.Version + 1);
                    eventName = "EVIDENCE_REQUESTED"; break;
                case "resolve":
                    if (t.Status != DisputeStatus.INVESTIGATING || t.AssignedToUserId != Actor)
                        throw new DisputeStateConflictException("Chỉ người đang nhận xử lý được kết luận.", await Map(t, ct));
                    if (!Enum.TryParse<DisputeStatus>(r.ResolutionStatus, out var status) || status is not
                        (DisputeStatus.RESOLVED_FAVOR_BUYER or DisputeStatus.RESOLVED_FAVOR_SELLER or DisputeStatus.REJECTED))
                        throw new BadRequestException("Kết quả giải quyết không hợp lệ.");
                    reason = Text(r.ResolutionNotes, 10, 2000, "Kết luận");
                    t.Status = status; t.AdminResolutionNotes = reason; t.ResolvedByUserId = Actor;
                    t.ResolvedByAdminId = Admin ? Actor : null; t.ResolvedAt = Now;
                    eventName = status == DisputeStatus.REJECTED ? "REJECTED" : "RESOLVED";
                    break;
                default: throw new BadRequestException("Thao tác không hợp lệ.");
            }
            t.Version++; t.UpdatedDate = Now; t.UpdatedBy = Actor.ToString();
            await Event(t, eventName, action is not ("proofs" or "resolve" or "request-evidence"), reason, r.RequestId, ct,
                from, oldAssignee, oldDue);
            if (action is "resolve" or "proofs" or "request-evidence") Outbox(t, eventName, evidenceRequest);
            return await Map(t, ct);
        }, ct);
    }
    private async Task Event(DisputeTicket t, string action, bool internalOnly, string? reason, Guid? requestId,
        CancellationToken ct, string? from = null, Guid? fromAssignee = null, DateTime? fromDue = null)
    {
        var name = await db.UserAccounts.Where(x => x.Id == Actor).Select(x => x.UserProfile != null
            ? x.UserProfile.FullName : x.UserName).FirstOrDefaultAsync(ct) ?? "Thành viên";
        db.DisputeEvents.Add(new() { Id = Guid.NewGuid(), TicketId = t.Id, ActorUserId = Actor,
            ActorDisplayName = name.Length > 200 ? name[..200] : name, Action = action, IsInternal = internalOnly,
            Reason = reason, FromStatus = from, ToStatus = t.Status.ToString(), FromAssigneeId = fromAssignee,
            ToAssigneeId = t.AssignedToUserId, OldReviewDueAt = fromDue, NewReviewDueAt = t.ReviewDueAt,
            TicketVersion = t.Version, OccurredAtUtc = Now, RequestId = requestId });
    }
    private void Outbox(DisputeTicket t, string action, DisputeEvidenceRequestDto? evidenceRequest = null) => db.DisputeOutboxMessages.Add(new() {
        Id = Guid.NewGuid(), TicketId = t.Id, Action = action, CreatedAtUtc = Now, AvailableAtUtc = Now,
        PayloadJson = evidenceRequest == null
            ? JsonSerializer.Serialize(new { outcome = t.Status.ToString(), summary = t.AdminResolutionNotes, resolvedAt = t.ResolvedAt })
            : JsonSerializer.Serialize(evidenceRequest) });
    private async Task Attach(DisputeTicket t, List<Guid> ids, string? description, CancellationToken ct)
    {
        if (ids.Distinct().Count() != ids.Count || ids.Count > 10) throw new BadRequestException("Danh sách ảnh không hợp lệ.");
        if (description?.Length > 500) throw new BadRequestException("Mô tả ảnh tối đa 500 ký tự.");
        if (await db.DisputeAssets.CountAsync(x => x.TicketId == t.Id, ct) + ids.Count > 10) throw new BadRequestException("Tối đa 10 ảnh mỗi hồ sơ.");
        var assets = await db.DisputeAssets.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        if (assets.Count != ids.Count || assets.Any(x => x.UploadedByUserId != Actor || x.TradeId != t.TradeTransactionId
            || x.TicketId != null || x.ExpiresAtUtc <= Now)) throw new BadRequestException("Ảnh không thuộc yêu cầu này hoặc đã hết hạn.");
        foreach (var a in assets) { a.TicketId = t.Id; a.Description = description?.Trim(); }
    }
    public async Task<Guid> UploadAsync(Guid tradeId, IFormFile file, CancellationToken ct)
    {
        if (file.Length < 1 || file.Length > 5 * 1024 * 1024) throw new BadRequestException("Ảnh tối đa 5 MB.");
        var trade = await Trade(tradeId, ct);
        if (!Party(trade)) throw new ForbiddenAccessException("Bạn không thuộc giao dịch.");
        using var data = new MemoryStream(); await file.CopyToAsync(data, ct);
        var bytes = data.ToArray();
        if (bytes.Length != file.Length) throw new BadRequestException("Dữ liệu ảnh không hợp lệ.");
        var type = DisputeImageValidator.Validate(bytes);
        return await Locked(tradeId, async () => {
            var t = await Trade(tradeId, ct);
            if (!Party(t)) throw new ForbiddenAccessException("Bạn không thuộc giao dịch.");
            var ticket = await db.DisputeTickets.Where(x => x.TradeTransactionId == tradeId).OrderByDescending(x => x.CreatedDate).FirstOrDefaultAsync(ct);
            if (ticket != null && !Active(ticket)) throw new BadRequestException("Hồ sơ đã kết thúc.");
            if (ticket == null && EligibilityReason(t) is { } invalid) throw new BadRequestException(invalid);
            if (await db.DisputeAssets.CountAsync(x => x.UploadedByUserId == Actor && x.UploadedAtUtc > Now.AddHours(-1), ct) >= 30
                || await db.DisputeAssets.CountAsync(x => x.UploadedByUserId == Actor && x.TicketId == null, ct) >= 20)
                throw new BadRequestException("Đã đạt giới hạn ảnh tải lên. Vui lòng thử lại sau.");
            var asset = new DisputeAsset { Id = Guid.NewGuid(), TradeId = tradeId, UploadedByUserId = Actor,
                Content = bytes, ContentType = type, FileName = "evidence" + (type == "image/png" ? ".png" : type == "image/webp" ? ".webp" : ".jpg"),
                UploadedAtUtc = Now, ExpiresAtUtc = Now.AddHours(24) };
            db.DisputeAssets.Add(asset); return asset.Id;
        }, ct);
    }
    public async Task<(byte[] Content, string ContentType, string FileName)> ContentAsync(Guid id, Guid assetId, CancellationToken ct)
    {
        var t = await Ticket(id, ct); ReadPermission(t, false);
        var a = await db.DisputeAssets.SingleOrDefaultAsync(x => x.Id == assetId && x.TicketId == id, ct)
            ?? throw new NotFoundException("Không tìm thấy bằng chứng.");
        return (a.Content, a.ContentType, a.FileName);
    }
    public async Task<PagedResult<DisputeHoldDto>> HoldsAsync(int pageIndex, int pageSize, CancellationToken ct)
    {
        RequireStaff(); if (!Admin) throw new ForbiddenAccessException("Cần quyền quản trị viên."); Paging(pageIndex, pageSize);
        var q = db.TradeDisputeHolds.Where(x => x.ReleasedAtUtc == null && db.TradeTransactions.Any(
            t => t.Id == x.TradeId && t.BuyerId != Actor && t.SellerId != Actor));
        var count = await q.CountAsync(ct); var rows = await q.OrderBy(x => x.HeldAtUtc).ThenBy(x => x.Id)
            .Skip(checked((pageIndex - 1) * pageSize)).Take(pageSize).ToListAsync(ct);
        var result = new List<DisputeHoldDto>();
        foreach (var h in rows) result.Add(HoldDto(h, await Ticket(h.TicketId, ct)));
        return new(result, count, pageIndex, pageSize);
    }
    public async Task<DisputeHoldDto> ResumeAsync(Guid id, DisputeMutationRequest r, CancellationToken ct)
    {
        RequireStaff(); if (!Admin) throw new ForbiddenAccessException("Cần quyền quản trị viên.");
        var initial = await db.TradeDisputeHolds.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Không tìm thấy hold.");
        return await Locked(initial.TradeId, async () => {
            var h = await db.TradeDisputeHolds.SingleAsync(x => x.Id == id, ct); var t = await Ticket(h.TicketId, ct); RequireStaff(t.TradeTransaction!);
            if (r.ExpectedVersion is null or < 1) throw new BadRequestException("Cần expectedVersion của hold.");
            if (h.Version != r.ExpectedVersion || h.ReleasedAtUtc != null) throw new DisputeStateConflictException("Hold đã thay đổi.", HoldDto(h, t));
            if (!HoldDto(h, t).CanResume || t.TradeTransaction!.TradeTransactionStatus != TradeTransactionStatus.PendingTransfer)
                throw new BadRequestException("Chỉ tiếp tục giao dịch sau kết luận có lợi người bán hoặc bác phản ánh. Hồ sơ có lợi người mua cần xử lý giao dịch riêng.");
            h.ReleaseReason = Text(r.Reason, 1, 500, "Lý do tiếp tục"); h.ReleasedAtUtc = Now; h.ReleasedByUserId = Actor; h.Version++;
            var trade = t.TradeTransaction!;
            if (h.TransferSecondsRemaining.HasValue) trade.TransferDeadline = Now.AddSeconds(h.TransferSecondsRemaining.Value);
            if (h.LiquidationSecondsRemaining.HasValue) trade.LiquidationDeadline = Now.AddSeconds(h.LiquidationSecondsRemaining.Value);
            db.DisputeResumeTradeId = trade.Id;
            await Event(t, "HOLD_RELEASED", false, h.ReleaseReason, null, ct);
            db.DisputeOutboxMessages.Add(new() { Id = Guid.NewGuid(), TicketId = t.Id, Action = "RESUME",
                CreatedAtUtc = Now, AvailableAtUtc = Now, PayloadJson = JsonSerializer.Serialize(new { trade.AuctionId, TradeId = trade.Id,
                    trade.TransferDeadline, trade.LiquidationDeadline }) });
            return HoldDto(h, t);
        }, ct);
    }
}
