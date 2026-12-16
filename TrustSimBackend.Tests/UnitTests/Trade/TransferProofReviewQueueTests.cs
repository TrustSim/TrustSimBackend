using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.API.Controllers;
using TrustSimBackend.API.Middlewares;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Trade.Commands;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Queries;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Workers.Trade;
using TrustSimBackend.Tests.Common;
using Xunit;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Tests.UnitTests.Trade;

/// <summary>
/// Bộ kiểm thử toàn diện cho Phases 1–5: TransferProof claim, khóa mềm, optimistic concurrency,
/// audit append-only, review/withdraw cạnh tranh, hàng đợi 4 view lọc tại DB và polling contract.
/// </summary>
public class TransferProofReviewQueueTests
{
    private sealed class FakeClock : ISystemClock
    {
        public DateTime UtcNow { get; set; }
        public FakeClock(DateTime initialUtc) => UtcNow = DateTime.SpecifyKind(initialUtc, DateTimeKind.Utc);
    }

    /* ═══════════════════════════════════════════════════════════════════
       PHASE 1: EF MODEL MAPPING, CONCURRENCY TOKEN, INDEXES & ATOMIC CAS
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public void EfModel_TransferProofAndReviewAudit_ShouldMapSnakeCaseColumnsConcurrencyTokenAndIndexes()
    {
        var options = new DbContextOptionsBuilder<TrustSimDbContext>()
            .UseNpgsql("Host=localhost;Database=trustsim_schema_check;Username=postgres;Password=postgres", o => o.UseVector())
            .Options;

        using var ctx = new TrustSimDbContext(options);

        var proofEntity = ctx.Model.FindEntityType(typeof(TransferProof))!;
        var proofStore = StoreObjectIdentifier.Table(proofEntity.GetTableName()!, proofEntity.GetSchema());
        proofEntity.GetTableName().Should().Be("transfer_proofs");

        var versionProp = proofEntity.FindProperty(nameof(TransferProof.Version))!;
        versionProp.IsConcurrencyToken.Should().BeTrue();
        versionProp.GetColumnName(proofStore).Should().Be("version");
        proofEntity.FindProperty(nameof(TransferProof.AssignedToUserId))!.GetColumnName(proofStore).Should().Be("assigned_to_user_id");
        proofEntity.FindProperty(nameof(TransferProof.ReviewDueAt))!.GetColumnName(proofStore).Should().Be("review_due_at");
        proofEntity.FindProperty(nameof(TransferProof.IsPriority))!.GetColumnName(proofStore).Should().Be("is_priority");

        // Giữ nguyên unique PENDING hiện có và thêm index hàng đợi
        var proofIndexes = proofEntity.GetIndexes().ToList();
        proofIndexes.Should().Contain(i => i.IsUnique && i.GetFilter() == "proof_status = 'PENDING'");
        proofIndexes.Should().Contain(i => i.IsUnique && i.GetFilter() == "idempotency_key IS NOT NULL");
        proofIndexes.Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "ProofStatus", "AssignedToUserId", "ReviewDueAt" }));
        proofIndexes.Should().Contain(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "ProofStatus", "IsPriority", "CreatedDate", "Id" }));

        var eventEntity = ctx.Model.FindEntityType(typeof(TransferProofReviewEvent))!;
        eventEntity.GetTableName().Should().Be("transfer_proof_review_events");
        eventEntity.GetForeignKeys().Should().OnlyContain(fk => fk.DeleteBehavior == DeleteBehavior.Restrict);
        eventEntity.GetIndexes().Should().Contain(i => i.IsUnique && i.GetFilter() == "open_request_id IS NOT NULL");

        var outboxEntity = ctx.Model.FindEntityType(typeof(TransferProofOutboxMessage))!;
        outboxEntity.GetTableName().Should().Be("transfer_proof_outbox_messages");
        outboxEntity.GetIndexes().Should().Contain(i => i.IsUnique && i.Properties.Single().Name == nameof(TransferProofOutboxMessage.DeduplicationKey));
    }

    [Fact]
    public async Task TryClaimAsync_WhenTwoStaffClaimSameVersionConcurrently_ShouldAllowExactlyOneWinnerAndOneEvent()
    {
        var dbName = $"proof-claim-race-{Guid.NewGuid():N}";
        var now = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var (proofId, _, _, _, staffA, staffB, _) = await SeedBasicProofFixtureAsync(dbName, now);

        async Task<TransferProofAtomicTransitionResult> AttemptClaimAsync(Guid staffId, string staffName)
        {
            await using var ctx = CreateInMemoryContext(dbName);
            var repo = new TransferProofReviewRepository(ctx);
            return await repo.TryClaimAsync(proofId, expectedVersion: 1, staffId, staffName, now, now.AddHours(24));
        }

        var results = await Task.WhenAll(
            AttemptClaimAsync(staffA, "Nguyễn A"),
            AttemptClaimAsync(staffB, "Trần B"));

        results.Count(r => r.Succeeded).Should().Be(1);
        results.Count(r => !r.Succeeded).Should().Be(1);

        await using var verifyCtx = CreateInMemoryContext(dbName);
        var proof = await verifyCtx.TransferProofs.AsNoTracking().SingleAsync(p => p.Id == proofId);
        proof.Version.Should().Be(2);
        proof.AssignedToUserId.HasValue.Should().BeTrue();
        new[] { staffA, staffB }.Should().Contain(proof.AssignedToUserId!.Value);
        proof.ReviewDueAt.Should().Be(now.AddHours(24));

        var events = await verifyCtx.TransferProofReviewEvents.AsNoTracking().Where(e => e.TransferProofId == proofId).ToListAsync();
        events.Should().HaveCount(1);
        events[0].Action.Should().Be(TransferProofReviewAction.CLAIMED);
        events[0].ProofVersion.Should().Be(2);
    }

    /* ═══════════════════════════════════════════════════════════════════
       PHASE 2: ASSIGNMENT, REASSIGN, UNASSIGN, PRIORITY, OPEN & 409 ENVELOPE
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task AssignmentLifecycle_ClaimReassignUnassignPriorityAndOpen_ShouldEnforceRulesAndAuditTimeline()
    {
        var dbName = $"proof-lifecycle-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc));
        var (proofId, _, _, _, adminId, consultantId, _) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        var settings = Options.Create(new TransferProofReviewSettings { SlaHours = 12, EnforceStrictVersionAndAssignment = true });
        var handler = new TransferProofReviewAssignmentHandlers(uow, clock, settings, NullLogger<TransferProofReviewAssignmentHandlers>.Instance);

        // 1. OPENED dedup theo openRequestId và KHÔNG tăng proof version
        var openReqId = Guid.NewGuid();
        var open1 = await handler.Handle(new OpenTransferProofReviewCommand(proofId, consultantId, IsAdmin: false, IsConsultant: true, openReqId), CancellationToken.None);
        var open2 = await handler.Handle(new OpenTransferProofReviewCommand(proofId, consultantId, IsAdmin: false, IsConsultant: true, openReqId), CancellationToken.None);
        open1.State.Version.Should().Be(1);
        open2.State.Version.Should().Be(1);
        open2.Events.TotalCount.Should().Be(1);
        open2.Events.Items[0].Action.Should().Be("OPENED");

        // 2. Consultant claim -> SLA = 12h theo config, version 1 -> 2
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        var claimed = await handler.Handle(new ClaimTransferProofCommand(proofId, consultantId, IsAdmin: false, IsConsultant: true, ExpectedVersion: 1), CancellationToken.None);
        claimed.Version.Should().Be(2);
        claimed.AssignedToUserId.Should().Be(consultantId);
        claimed.AssignedToDisplayName.Should().Be("Tư vấn viên B");
        claimed.ReviewDueAt.Should().Be(clock.UtcNow.AddHours(12));
        claimed.IsOverdue.Should().BeFalse();
        claimed.Capabilities.CanReview.Should().BeTrue();
        claimed.Capabilities.CanClaim.Should().BeFalse();

        // 3. Re-claim cùng người -> 409 conflict với latest snapshot, không reset SLA
        Func<Task> reclaim = async () => await handler.Handle(new ClaimTransferProofCommand(proofId, consultantId, IsAdmin: false, IsConsultant: true, ExpectedVersion: 2), CancellationToken.None);
        var reclaimEx = await reclaim.Should().ThrowAsync<TransferProofStateConflictException>();
        ((TransferProofReviewStateDto)reclaimEx.Which.Latest).Version.Should().Be(2);

        // 4. Consultant không được đặt priority / reassign / unassign -> 403
        Func<Task> consultantPriority = async () => await handler.Handle(new SetTransferProofPriorityCommand(proofId, consultantId, IsAdmin: false, IsPriority: true, "Gấp", 2), CancellationToken.None);
        await consultantPriority.Should().ThrowAsync<ForbiddenAccessException>();

        // 5. ADMIN đặt priority = true -> version 2 -> 3; đặt lại true (no-op) -> giữ nguyên version 3, không thêm event
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        var prio1 = await handler.Handle(new SetTransferProofPriorityCommand(proofId, adminId, IsAdmin: true, IsPriority: true, "Khách VIP cần xử lý sớm", 2), CancellationToken.None);
        prio1.Version.Should().Be(3);
        prio1.IsPriority.Should().BeTrue();
        var prioNoOp = await handler.Handle(new SetTransferProofPriorityCommand(proofId, adminId, IsAdmin: true, IsPriority: true, "Đặt lại", 3), CancellationToken.None);
        prioNoOp.Version.Should().Be(3);

        // 6. ADMIN reassign sang chính mình kèm deadline UTC mới -> version 3 -> 4
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        var newDue = clock.UtcNow.AddHours(30);
        var reassigned = await handler.Handle(new ReassignTransferProofCommand(proofId, adminId, IsAdmin: true, adminId, "Admin tiếp quản xử lý", newDue, 3), CancellationToken.None);
        reassigned.Version.Should().Be(4);
        reassigned.AssignedToUserId.Should().Be(adminId);
        reassigned.ReviewDueAt.Should().Be(newDue);

        // 7. ADMIN unassign -> xóa assignee/deadline nhưng GIỮ priority = true, version 4 -> 5
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        var unassigned = await handler.Handle(new UnassignTransferProofCommand(proofId, adminId, IsAdmin: true, "Trả về hàng đợi chung", 4), CancellationToken.None);
        unassigned.Version.Should().Be(5);
        unassigned.AssignedToUserId.Should().BeNull();
        unassigned.ReviewDueAt.Should().BeNull();
        unassigned.IsPriority.Should().BeTrue();
        unassigned.Capabilities.CanClaim.Should().BeTrue();

        // 8. Kiểm tra timeline đủ 5 event (OPENED, CLAIMED, PRIORITY_CHANGED, REASSIGNED, UNASSIGNED)
        var (events, total) = await uow.TransferProofReviews.GetEventsPagedAsync(proofId, 1, 50);
        total.Should().Be(5);
        events.Select(e => e.Action).Should().Equal(
            TransferProofReviewAction.OPENED,
            TransferProofReviewAction.CLAIMED,
            TransferProofReviewAction.PRIORITY_CHANGED,
            TransferProofReviewAction.REASSIGNED,
            TransferProofReviewAction.UNASSIGNED);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_WhenTransferProofStateConflictThrown_ShouldReturn409WithCodeAndLatest()
    {
        var latest = new TransferProofWithdrawConflictStateDto(
            ProofId: Guid.NewGuid(),
            ProofStatus: "APPROVED",
            Version: 3,
            UpdatedAt: DateTime.UtcNow,
            ServerTimeUtc: DateTime.UtcNow);

        var middleware = new GlobalExceptionMiddleware(
            _ => throw new TransferProofStateConflictException("Trạng thái hồ sơ đã thay đổi.", latest),
            NullLogger<GlobalExceptionMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.Should().Contain("TRANSFER_PROOF_STATE_CHANGED");
        body.Should().Contain("\"version\":3");
        body.Should().NotContain("assignedToDisplayName");
    }

    /* ═══════════════════════════════════════════════════════════════════
       PHASE 3: STRICT REVIEW/WITHDRAW CONCURRENCY, REDACTION & SIDE EFFECTS
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task ReviewProof_WhenAdminIsNotCurrentAssignee_ShouldThrow409AndNotEmitSideEffects()
    {
        var dbName = $"proof-non-assignee-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 14, 0, 0, DateTimeKind.Utc));
        var (proofId, _, _, _, adminId, consultantId, _) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        // Gán proof cho consultantId (version 1 -> 2)
        await uow.TransferProofReviews.TryClaimAsync(proofId, 1, consultantId, "Tư vấn viên B", clock.UtcNow, clock.UtcNow.AddHours(24));

        var notifMock = new Mock<INotificationService>();
        var delayMock = new Mock<IAuctionDelayQueueService>();
        var reviewHandler = new ReviewSimTransferProofCommandHandler(
            uow,
            new Mock<ILedgerService>().Object,
            notifMock.Object,
            new Mock<IPdfContractService>().Object,
            new Mock<IPdfSigningService>().Object,
            new Mock<ICloudStorageService>().Object,
            delayMock.Object,
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true }),
            clock);

        // ADMIN chưa được gán cố duyệt -> bị chặn 409 với latest snapshot
        Func<Task> act = async () => await reviewHandler.Handle(
            new ReviewSimTransferProofCommand(proofId, adminId, IsApproved: true, RejectionReason: null, ExpectedVersion: 2, IsAdmin: true, IsConsultant: false),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<TransferProofStateConflictException>();
        var latest = ex.Which.Latest.Should().BeOfType<TransferProofReviewStateDto>().Subject;
        latest.AssignedToUserId.Should().Be(consultantId);
        latest.Capabilities.CanReview.Should().BeFalse();

        notifMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), It.IsAny<NotificationType>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<object?>(),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WithdrawVsReview_WhenProofIsClaimedAndWithdrawWins_ReviewLosesWith409AndNoSideEffects()
    {
        var dbName = $"proof-withdraw-vs-review-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 15, 0, 0, DateTimeKind.Utc));
        var (proofId, _, sellerId, _, _, consultantId, _) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        // Consultant đã claim (version 1 -> 2), nhưng Người Bán vẫn có quyền withdraw!
        await uow.TransferProofReviews.TryClaimAsync(proofId, 1, consultantId, "Tư vấn viên B", clock.UtcNow, clock.UtcNow.AddHours(24));

        var delayMock = new Mock<IAuctionDelayQueueService>();
        var notifMock = new Mock<INotificationService>();
        var settings = Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true });

        var withdrawHandler = new WithdrawTransferProofCommandHandler(
            uow, delayMock.Object, NullLogger<WithdrawTransferProofCommandHandler>.Instance, Options.Create(new PlatformFeeSettings()), notifMock.Object, settings, clock);

        // 1. Người Bán withdraw thành công dù proof đang có assignee (version 2 -> 3); side effect đi qua durable outbox (không gọi trực tiếp trong HTTP request!)
        var withdrawResult = await withdrawHandler.Handle(
            new WithdrawTransferProofCommand(proofId, sellerId, ExpectedVersion: 2, Reason: "Ảnh bị mờ, cần chụp lại"),
            CancellationToken.None);
        withdrawResult.SimTransferStatus.Should().Be(SimTransferStatus.PENDING_SELLER_ACTION.ToString());
        delayMock.Verify(d => d.CancelJobAsync(It.IsAny<Guid>(), AuctionDelayJobTypes.LIQUIDATION_DEADLINE, It.IsAny<CancellationToken>()), Times.Never);

        var outboxCount = await ctx.TransferProofOutboxMessages.CountAsync(m => m.MessageType == "PROOF_WITHDRAWN_POST_COMMIT" && m.Status == "PENDING");
        outboxCount.Should().Be(1);

        // 2. Consultant cố duyệt với version cũ (2) -> nhận 409 WITHDRAWN và không tạo side effect nào
        var reviewNotifMock = new Mock<INotificationService>();
        var reviewHandler = new ReviewSimTransferProofCommandHandler(
            uow,
            new Mock<ILedgerService>().Object,
            reviewNotifMock.Object,
            new Mock<IPdfContractService>().Object,
            new Mock<IPdfSigningService>().Object,
            new Mock<ICloudStorageService>().Object,
            new Mock<IAuctionDelayQueueService>().Object,
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            settings,
            clock);

        Func<Task> staleReview = async () => await reviewHandler.Handle(
            new ReviewSimTransferProofCommand(proofId, consultantId, IsApproved: true, RejectionReason: null, ExpectedVersion: 2, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);

        var ex = await staleReview.Should().ThrowAsync<TransferProofStateConflictException>();
        var latest = ex.Which.Latest.Should().BeOfType<TransferProofReviewStateDto>().Subject;
        latest.ProofStatus.Should().Be("WITHDRAWN");
        latest.Version.Should().Be(3);

        reviewNotifMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), It.IsAny<NotificationType>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<object?>(),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Withdraw_WhenStaleVersionAfterReviewApproval_ShouldReturn409WithRedactedLatestAndNoStaffInfo()
    {
        var dbName = $"proof-withdraw-redacted-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 16, 0, 0, DateTimeKind.Utc));
        var (proofId, _, sellerId, _, _, consultantId, _) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        await uow.TransferProofReviews.TryClaimAsync(proofId, 1, consultantId, "Tư vấn viên B", clock.UtcNow, clock.UtcNow.AddHours(24));
        await uow.TransferProofReviews.TryCompleteReviewDecisionAsync(proofId, 2, consultantId, ProofStatus.APPROVED, null, consultantId, "Tư vấn viên B", clock.UtcNow);

        var delayMock = new Mock<IAuctionDelayQueueService>();
        var withdrawHandler = new WithdrawTransferProofCommandHandler(
            uow,
            delayMock.Object,
            NullLogger<WithdrawTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            notificationService: null,
            Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true }),
            clock);

        Func<Task> act = async () => await withdrawHandler.Handle(
            new WithdrawTransferProofCommand(proofId, sellerId, ExpectedVersion: 2),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<TransferProofStateConflictException>();
        var redacted = ex.Which.Latest.Should().BeOfType<TransferProofWithdrawConflictStateDto>().Subject;
        redacted.ProofStatus.Should().Be("APPROVED");
        redacted.Version.Should().Be(3);

        var json = JsonSerializer.Serialize(redacted);
        json.Should().NotContain("AssignedTo");
        json.Should().NotContain("Tư vấn viên B");
        delayMock.Verify(d => d.CancelJobAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /* ═══════════════════════════════════════════════════════════════════
       PHASE 4: FOUR-VIEW DB QUEUE, OVERDUE BOUNDARY, SORT & POLLING HEADERS
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task QueueQuery_FourViewsTimeBoundarySortingAndTerminalExclusion_ShouldFilterCorrectlyAtDb()
    {
        var dbName = $"proof-queue-views-{Guid.NewGuid():N}";
        var baseNow = new DateTime(2026, 11, 25, 18, 0, 0, DateTimeKind.Utc);
        var clock = new FakeClock(baseNow);

        var adminId = Guid.NewGuid();
        var staffA = Guid.NewGuid();
        var staffB = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();

        await using (var seedCtx = CreateInMemoryContext(dbName))
        {
            seedCtx.UserAccounts.AddRange(
                CreateUser(adminId, "admin_q", "Quản trị Q", UserRole.ADMIN),
                CreateUser(staffA, "staff_a", "Nhân viên A", UserRole.CONSULTANT),
                CreateUser(staffB, "staff_b", "Nhân viên B", UserRole.CONSULTANT),
                CreateUser(sellerId, "seller_q", "Người bán Q", UserRole.USER),
                CreateUser(buyerId, "buyer_q", "Người mua Q", UserRole.USER));

            // 1. Unassigned, normal
            SeedTradeWithProof(seedCtx, sellerId, buyerId, "TRD-Q1", "AUC-Q1", "0901000001", ProofStatus.PENDING,
                assignedTo: null, dueAt: null, isPriority: false, createdAt: baseNow.AddMinutes(-30));
            // 2. Assigned to staffA, due == now (chưa quá hạn!), priority = true
            SeedTradeWithProof(seedCtx, sellerId, buyerId, "TRD-Q2", "AUC-Q2", "0901000002", ProofStatus.PENDING,
                assignedTo: staffA, dueAt: baseNow, isPriority: true, createdAt: baseNow.AddMinutes(-20));
            // 3. Assigned to staffB, due < now (quá hạn!), priority = false
            SeedTradeWithProof(seedCtx, sellerId, buyerId, "TRD-Q3", "AUC-Q3", "0901000003", ProofStatus.PENDING,
                assignedTo: staffB, dueAt: baseNow.AddMinutes(-5), isPriority: false, createdAt: baseNow.AddMinutes(-40));
            // 4. Terminal APPROVED (không được xuất hiện trong bất kỳ view queue PENDING nào)
            SeedTradeWithProof(seedCtx, sellerId, buyerId, "TRD-Q4", "AUC-Q4", "0901000004", ProofStatus.APPROVED,
                assignedTo: staffA, dueAt: baseNow.AddHours(-2), isPriority: true, createdAt: baseNow.AddMinutes(-50));

            await seedCtx.SaveChangesAsync();
        }

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        var queryHandler = new TransferProofReviewQueryHandlers(uow, clock, Options.Create(new QueryLimitSettings()));

        // UNASSIGNED -> chỉ TRD-Q1
        var unassigned = await queryHandler.Handle(new GetTransferProofReviewQueueQuery("UNASSIGNED", staffA, false, true), CancellationToken.None);
        unassigned.TotalCount.Should().Be(1);
        unassigned.Items[0].TradeTransactionCode.Should().Be("TRD-Q1");

        // MINE cho staffA -> TRD-Q2 (không có TRD-Q4 vì đã APPROVED)
        var mineA = await queryHandler.Handle(new GetTransferProofReviewQueueQuery("MINE", staffA, false, true), CancellationToken.None);
        mineA.TotalCount.Should().Be(1);
        mineA.Items[0].TradeTransactionCode.Should().Be("TRD-Q2");
        mineA.Items[0].IsOverdue.Should().BeFalse(); // dueAt == now chưa quá hạn!

        // MINE cho staffB -> TRD-Q3
        var mineB = await queryHandler.Handle(new GetTransferProofReviewQueueQuery("MINE", staffB, false, true), CancellationToken.None);
        mineB.TotalCount.Should().Be(1);
        mineB.Items[0].TradeTransactionCode.Should().Be("TRD-Q3");

        // OVERDUE tại baseNow -> chỉ TRD-Q3 (TRD-Q2 có due == now nên chưa quá hạn)
        var overdueNow = await queryHandler.Handle(new GetTransferProofReviewQueueQuery("OVERDUE", adminId, true, false), CancellationToken.None);
        overdueNow.TotalCount.Should().Be(1);
        overdueNow.Items[0].TradeTransactionCode.Should().Be("TRD-Q3");
        overdueNow.Items[0].AssignedToDisplayName.Should().Be("Nhân viên B");

        // PRIORITY -> TRD-Q2 (hiển thị khóa của Nhân viên A cho staffB/admin thấy)
        var priority = await queryHandler.Handle(new GetTransferProofReviewQueueQuery("PRIORITY", staffB, false, true), CancellationToken.None);
        priority.TotalCount.Should().Be(1);
        priority.Items[0].TradeTransactionCode.Should().Be("TRD-Q2");
        priority.Items[0].AssignedToDisplayName.Should().Be("Nhân viên A");
        priority.Items[0].Capabilities.CanReview.Should().BeFalse();

        // Thời gian trôi qua 1 giây mà không có mutation nào -> TRD-Q2 tự chuyển vào OVERDUE và xếp trước TRD-Q3 nhờ IsPriority DESC!
        clock.UtcNow = baseNow.AddSeconds(1);
        var overdueLater = await queryHandler.Handle(new GetTransferProofReviewQueueQuery("OVERDUE", adminId, true, false), CancellationToken.None);
        overdueLater.TotalCount.Should().Be(2);
        overdueLater.Items.Select(i => i.TradeTransactionCode).Should().Equal("TRD-Q2", "TRD-Q3");

        // Invalid view -> 400
        Func<Task> badView = async () => await queryHandler.Handle(new GetTransferProofReviewQueueQuery("INVALID_VIEW", adminId, true, false), CancellationToken.None);
        await badView.Should().ThrowAsync<BadRequestException>();
    }

    /* ═══════════════════════════════════════════════════════════════════
       RE-REVIEW FIXES (FINDINGS 1–6): DURABLE OUTBOX CONSUMER, CONFIRM BYPASS,
       409 ON COMPLETED/CANCELLED & REAL POSTGRESQL BARRIER CONCURRENCY TESTS
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task OutboxProcessor_WhenPdfUploadFailsThenRecovers_ShouldRetryAndCompleteIdempotently()
    {
        var dbName = $"outbox-retry-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 20, 0, 0, DateTimeKind.Utc));
        var (proofId, tradeId, _, _, _, _, auctionId) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);

        await using (var seedCtx = CreateInMemoryContext(dbName))
        {
            var trade = await seedCtx.TradeTransactions.Include(t => t.TransferContract).FirstAsync(t => t.Id == tradeId);
            trade.TransferContract = new TransferContract
            {
                Id = Guid.NewGuid(),
                TradeTransactionId = tradeId,
                ContractStatus = ContractStatus.COMPLETED,
                DocumentUrl = "https://cdn.trustsim.vn/contracts/doc2.pdf",
                DocumentHash = new string('a', 64)
            };
            seedCtx.TransferProofOutboxMessages.Add(new TransferProofOutboxMessage
            {
                Id = Guid.NewGuid(),
                DeduplicationKey = $"TRADE_COMPLETE_SIDE_EFFECTS:{tradeId:N}",
                MessageType = "TRADE_COMPLETE_POST_COMMIT",
                TradeId = tradeId,
                TransferProofId = proofId,
                PayloadJson = JsonSerializer.Serialize(new { tradeId, auctionId, escrowAmount = 10_000_000m, platformFeeAmount = 500_000m, netSellerPayout = 9_500_000m }),
                Status = "PENDING",
                CreatedAtUtc = clock.UtcNow
            });
            await seedCtx.SaveChangesAsync();
        }

        var uploadShouldFail = true;
        var uploadCalls = 0;
        var notifCalls = 0;

        var delayMock = new Mock<IAuctionDelayQueueService>();
        var pdfContractMock = new Mock<IPdfContractService>();
        pdfContractMock.Setup(p => p.GenerateLiquidationMinutePdfAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[] { 1, 2, 3, 4 });
        pdfContractMock.Setup(p => p.GetStampBoxesAsync(tradeId, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SignatureStampBoxDto>());

        var pdfSignMock = new Mock<IPdfSigningService>();
        pdfSignMock.Setup(s => s.SignPdfPadesAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PadesSignResult(new byte[] { 5, 6, 7 }, new string('b', 64), "SER01", clock.UtcNow, clock.UtcNow, "LOCAL"));

        var cloudMock = new Mock<ICloudStorageService>();
        cloudMock.Setup(c => c.UploadImageBytesAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                uploadCalls++;
                if (uploadShouldFail) throw new HttpRequestException("Supabase storage temporarily unavailable");
                return "https://cdn.trustsim.vn/contracts/liquidation-sealed.pdf";
            });

        var notifMock = new Mock<INotificationService>();
        notifMock.Setup(n => n.TrySendIdempotentNotificationAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<NotificationType>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<object?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref notifCalls))
            .ReturnsAsync(true);

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        var processor = new TransferProofOutboxProcessor(
            uow, delayMock.Object, pdfContractMock.Object, pdfSignMock.Object, cloudMock.Object, notifMock.Object, clock,
            NullLogger<TransferProofOutboxProcessor>.Instance, Options.Create(new WorkerScheduleSettings()));

        // Lần 1: Upload PDF lỗi -> message về PENDING với Attempts = 1 và NextAttemptAtUtc > now
        (await processor.ProcessNextBatchAsync("worker-1")).Should().Be(1);
        var afterFail = await ctx.TransferProofOutboxMessages.AsNoTracking().SingleAsync();
        afterFail.Status.Should().Be("PENDING");
        afterFail.Attempts.Should().Be(1);
        afterFail.NextAttemptAtUtc.Should().BeAfter(clock.UtcNow);
        notifCalls.Should().Be(0);

        // Chưa đến hạn backoff -> chưa claim lại
        (await processor.ProcessNextBatchAsync("worker-2")).Should().Be(0);

        // Qua hạn backoff & storage hồi phục -> xử lý thành công, đánh dấu PROCESSED, lưu URL PDF và gửi 2 thông báo
        uploadShouldFail = false;
        clock.UtcNow = afterFail.NextAttemptAtUtc!.Value.AddSeconds(1);
        (await processor.ProcessNextBatchAsync("worker-2")).Should().Be(1);

        var afterSuccess = await ctx.TransferProofOutboxMessages.AsNoTracking().SingleAsync();
        afterSuccess.Status.Should().Be("PROCESSED");
        afterSuccess.ProcessedAtUtc.Should().NotBeNull();
        uploadCalls.Should().Be(2);
        notifCalls.Should().Be(2);

        // Chạy thêm 1 vòng -> không xử lý lại message đã PROCESSED
        (await processor.ProcessNextBatchAsync("worker-3")).Should().Be(0);
    }

    [Fact]
    public async Task OutboxProcessor_WhenTwoWorkersPollConcurrently_ShouldLeaseMessageOnlyOnce()
    {
        var dbName = $"outbox-concurrent-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 20, 30, 0, DateTimeKind.Utc));
        var (proofId, tradeId, _, _, _, _, _) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);

        await using (var seedCtx = CreateInMemoryContext(dbName))
        {
            seedCtx.TransferProofOutboxMessages.Add(new TransferProofOutboxMessage
            {
                Id = Guid.NewGuid(),
                DeduplicationKey = $"CONC_OUTBOX:{proofId:N}",
                MessageType = "PROOF_REVIEW_NOTIFICATION",
                TradeId = tradeId,
                TransferProofId = proofId,
                PayloadJson = JsonSerializer.Serialize(new { tradeId, proofId, isTargetSeller = true, isApproved = true }),
                Status = "PENDING",
                CreatedAtUtc = clock.UtcNow
            });
            await seedCtx.SaveChangesAsync();
        }

        async Task<int> ClaimAsync(string workerId)
        {
            await using var ctx = CreateInMemoryContext(dbName);
            var repo = new TransferProofReviewRepository(ctx);
            var batch = await repo.ClaimOutboxBatchAsync(workerId, clock.UtcNow, TimeSpan.FromMinutes(2), batchSize: 5);
            return batch.Count;
        }

        var counts = await Task.WhenAll(ClaimAsync("worker-A"), ClaimAsync("worker-B"));
        counts.Sum().Should().Be(1);
    }

    [Fact]
    public async Task ConfirmSimTransfer_InStrictMode_WhenPendingBuyerProofIsAssignedToStaff_ShouldThrow409AndNotAutoApprove()
    {
        var dbName = $"confirm-bypass-guard-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 21, 0, 0, DateTimeKind.Utc));
        var (sellerProofId, tradeId, _, buyerId, _, consultantId, auctionId) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);
        var buyerProofId = Guid.NewGuid();

        await using (var setupCtx = CreateInMemoryContext(dbName))
        {
            var sellerProof = await setupCtx.TransferProofs.FirstAsync(p => p.Id == sellerProofId);
            sellerProof.ProofStatus = ProofStatus.APPROVED;
            sellerProof.Version = 2;

            var simTransfer = await setupCtx.SimTransfers.FirstAsync(s => s.TradeTransactionId == tradeId);
            simTransfer.SimTransferStatus = SimTransferStatus.BUYER_PROOF_SUBMITTED;

            setupCtx.TransferProofs.Add(new TransferProof
            {
                Id = buyerProofId,
                AuctionId = auctionId,
                SimTransferId = simTransfer.Id,
                SubmittedByUserId = buyerId,
                ProofType = TransferProofType.BUYER_RECEIPT,
                ProofStatus = ProofStatus.PENDING,
                AssignedToUserId = consultantId,
                ClaimedAt = clock.UtcNow,
                ReviewDueAt = clock.UtcNow.AddHours(24),
                Version = 2,
                CreatedDate = clock.UtcNow,
                UpdatedDate = clock.UtcNow
            });
            await setupCtx.SaveChangesAsync();
        }

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        var confirmHandler = new ConfirmSimTransferCommandHandler(
            uow,
            new Mock<ILedgerService>().Object,
            new Mock<INotificationService>().Object,
            new Mock<IPdfContractService>().Object,
            new Mock<IPdfSigningService>().Object,
            new Mock<ICloudStorageService>().Object,
            new Mock<IAuctionDelayQueueService>().Object,
            NullLogger<ConfirmSimTransferCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true }),
            clock);

        Func<Task> act = async () => await confirmHandler.Handle(new ConfirmSimTransferCommand(tradeId, buyerId), CancellationToken.None);
        var ex = await act.Should().ThrowAsync<TransferProofStateConflictException>();
        var latest = ex.Which.Latest.Should().BeOfType<TransferProofWithdrawConflictStateDto>().Subject;
        latest.ProofId.Should().Be(buyerProofId);
        latest.ProofStatus.Should().Be("PENDING");

        // Xác nhận buyer proof KHÔNG bị tự duyệt lén và transfer chưa COMPLETED
        var buyerProofAfter = await ctx.TransferProofs.AsNoTracking().SingleAsync(p => p.Id == buyerProofId);
        buyerProofAfter.ProofStatus.Should().Be(ProofStatus.PENDING);
        buyerProofAfter.Version.Should().Be(2);
    }

    [Theory]
    [InlineData(SimTransferStatus.COMPLETED)]
    [InlineData(SimTransferStatus.CANCELLED)]
    public async Task StrictReviewAndWithdraw_WhenTransferAlreadyTerminal_ShouldReturn409WithLatestInsteadOf400(SimTransferStatus terminalStatus)
    {
        var dbName = $"terminal-409-{terminalStatus}-{Guid.NewGuid():N}";
        var clock = new FakeClock(new DateTime(2026, 11, 25, 21, 30, 0, DateTimeKind.Utc));
        var (proofId, tradeId, sellerId, _, _, consultantId, _) = await SeedBasicProofFixtureAsync(dbName, clock.UtcNow);

        await using (var setupCtx = CreateInMemoryContext(dbName))
        {
            var simTransfer = await setupCtx.SimTransfers.FirstAsync(s => s.TradeTransactionId == tradeId);
            simTransfer.SimTransferStatus = terminalStatus;
            var proof = await setupCtx.TransferProofs.FirstAsync(p => p.Id == proofId);
            proof.AssignedToUserId = consultantId;
            proof.ProofStatus = terminalStatus == SimTransferStatus.COMPLETED ? ProofStatus.APPROVED : ProofStatus.REJECTED;
            proof.Version = 3;
            await setupCtx.SaveChangesAsync();
        }

        await using var ctx = CreateInMemoryContext(dbName);
        var uow = BuildInMemoryUow(ctx);
        var settings = Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true });

        // 1. Stale review sau khi COMPLETED/CANCELLED -> 409 kèm TransferProofReviewStateDto mới nhất (không trả 400!)
        var reviewHandler = new ReviewSimTransferProofCommandHandler(
            uow, new Mock<ILedgerService>().Object, new Mock<INotificationService>().Object,
            new Mock<IPdfContractService>().Object, new Mock<IPdfSigningService>().Object,
            new Mock<ICloudStorageService>().Object, new Mock<IAuctionDelayQueueService>().Object,
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance, Options.Create(new PlatformFeeSettings()), settings, clock);

        Func<Task> staleReview = async () => await reviewHandler.Handle(
            new ReviewSimTransferProofCommand(proofId, consultantId, IsApproved: true, null, ExpectedVersion: 2, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);
        var revEx = await staleReview.Should().ThrowAsync<TransferProofStateConflictException>();
        revEx.Which.Latest.Should().BeOfType<TransferProofReviewStateDto>()
            .Which.Version.Should().Be(3);

        // 2. Stale withdraw sau khi COMPLETED/CANCELLED -> 409 kèm snapshot REDACTED (không trả 400 và không lộ tên nhân viên!)
        var withdrawHandler = new WithdrawTransferProofCommandHandler(
            uow, new Mock<IAuctionDelayQueueService>().Object, NullLogger<WithdrawTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()), null, settings, clock);

        Func<Task> staleWithdraw = async () => await withdrawHandler.Handle(
            new WithdrawTransferProofCommand(proofId, sellerId, ExpectedVersion: 2),
            CancellationToken.None);
        var wdEx = await staleWithdraw.Should().ThrowAsync<TransferProofStateConflictException>();
        var redacted = wdEx.Which.Latest.Should().BeOfType<TransferProofWithdrawConflictStateDto>().Subject;
        redacted.Version.Should().Be(3);
        JsonSerializer.Serialize(redacted).Should().NotContain("AssignedTo");
    }

    /* ═══════════════════════════════════════════════════════════════════
       PHASE 5: REAL POSTGRESQL CONCURRENCY GATES (2 CONNECTIONS + BARRIER)
       ═══════════════════════════════════════════════════════════════════ */

    [PostgreSqlFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task TransferProofReview_PostgreSql_ConcurrentClaimOnTwoContexts_ShouldAllowOnlyOneWinner()
    {
        var connStr = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        TrustSimDbContext CreatePgCtx()
        {
            var opts = new DbContextOptionsBuilder<TrustSimDbContext>()
                .UseNpgsql(connStr, o => o.UseVector())
                .Options;
            return new TrustSimDbContext(opts);
        }

        var now = DateTime.UtcNow;
        var staffA = Guid.NewGuid();
        var staffB = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        Guid proofId, tradeId, auctionId, simId, prefixId, carrierId;

        await using (var seedCtx = CreatePgCtx())
        {
            seedCtx.UserAccounts.AddRange(
                CreateUser(staffA, $"pg_staff_a_{staffA:N}", "PG Staff A", UserRole.CONSULTANT),
                CreateUser(staffB, $"pg_staff_b_{staffB:N}", "PG Staff B", UserRole.CONSULTANT),
                CreateUser(sellerId, $"pg_seller_{sellerId:N}", "PG Seller", UserRole.USER),
                CreateUser(buyerId, $"pg_buyer_{buyerId:N}", "PG Buyer", UserRole.USER));

            (proofId, tradeId, auctionId) = SeedTradeWithProof(
                seedCtx, sellerId, buyerId, $"PG-TRD-{Guid.NewGuid():N}"[..18], $"PG-AUC-{Guid.NewGuid():N}"[..18],
                $"09{Random.Shared.Next(10000000, 99999999)}", ProofStatus.PENDING, null, null, false, now);

            var sim = seedCtx.SimNumbers.Local.First();
            simId = sim.Id;
            prefixId = sim.PhonePrefixId;
            carrierId = seedCtx.SimCarriers.Local.First().Id;
            await seedCtx.SaveChangesAsync();
        }

        try
        {
            using var barrier = new Barrier(2);

            async Task<TransferProofAtomicTransitionResult> RunClaimAsync(Guid staffId, string staffName)
            {
                await using var ctx = CreatePgCtx();
                await using var tx = await ctx.Database.BeginTransactionAsync();
                var repo = new TransferProofReviewRepository(ctx);
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                var res = await repo.TryClaimAsync(proofId, expectedVersion: 1, staffId, staffName, now, now.AddHours(24));
                if (res.Succeeded) await tx.CommitAsync();
                else await tx.RollbackAsync();
                return res;
            }

            var results = await Task.WhenAll(
                Task.Run(() => RunClaimAsync(staffA, "PG Staff A")),
                Task.Run(() => RunClaimAsync(staffB, "PG Staff B")));

            results.Count(r => r.Succeeded).Should().Be(1);
            results.Count(r => !r.Succeeded).Should().Be(1);

            await using var verifyCtx = CreatePgCtx();
            var proof = await verifyCtx.TransferProofs.AsNoTracking().SingleAsync(p => p.Id == proofId);
            proof.Version.Should().Be(2);
            new[] { staffA, staffB }.Should().Contain(proof.AssignedToUserId!.Value);

            var events = await verifyCtx.TransferProofReviewEvents.AsNoTracking().Where(e => e.TransferProofId == proofId).ToListAsync();
            events.Should().HaveCount(1);
            events[0].Action.Should().Be(TransferProofReviewAction.CLAIMED);

            // Kiểm chứng rollback khi transaction thất bại sau CAS: version và events không được thay đổi
            await using (var rbCtx = CreatePgCtx())
            await using (var rbTx = await rbCtx.Database.BeginTransactionAsync())
            {
                var repo = new TransferProofReviewRepository(rbCtx);
                var unassignRes = await repo.TryUnassignAsync(proofId, expectedVersion: 2, staffA, "PG Staff A", "Rollback test", now.AddMinutes(1));
                unassignRes.Succeeded.Should().BeTrue();
                await rbTx.RollbackAsync();
            }

            await using var afterRollbackCtx = CreatePgCtx();
            var proofAfterRb = await afterRollbackCtx.TransferProofs.AsNoTracking().SingleAsync(p => p.Id == proofId);
            proofAfterRb.Version.Should().Be(2);
            proofAfterRb.AssignedToUserId.Should().NotBeNull();
            (await afterRollbackCtx.TransferProofReviewEvents.CountAsync(e => e.TransferProofId == proofId)).Should().Be(1);

            // Kiểm chứng Review-vs-Withdraw cạnh tranh trên 2 connection độc lập với Barrier + parent FOR UPDATE lock
            using var rwBarrier = new Barrier(2);
            var assigneeId = proofAfterRb.AssignedToUserId!.Value;

            async Task<TransferProofAtomicTransitionResult> RunReviewAsync()
            {
                await using var ctx = CreatePgCtx();
                await using var tx = await ctx.Database.BeginTransactionAsync();
                var repo = new TransferProofReviewRepository(ctx);
                rwBarrier.SignalAndWait(TimeSpan.FromSeconds(10));
                await repo.TryAcquireTradeLockAsync(tradeId);
                var res = await repo.TryCompleteReviewDecisionAsync(proofId, expectedVersion: 2, assigneeId, ProofStatus.APPROVED, null, assigneeId, "PG Staff", now.AddMinutes(2));
                if (res.Succeeded) await tx.CommitAsync();
                else await tx.RollbackAsync();
                return res;
            }

            async Task<TransferProofAtomicTransitionResult> RunWithdrawAsync()
            {
                await using var ctx = CreatePgCtx();
                await using var tx = await ctx.Database.BeginTransactionAsync();
                var repo = new TransferProofReviewRepository(ctx);
                rwBarrier.SignalAndWait(TimeSpan.FromSeconds(10));
                await repo.TryAcquireTradeLockAsync(tradeId);
                var res = await repo.TryWithdrawAsync(proofId, expectedVersion: 2, sellerId, "PG Seller", "Rút cạnh tranh", now.AddMinutes(2));
                if (res.Succeeded) await tx.CommitAsync();
                else await tx.RollbackAsync();
                return res;
            }

            var rwResults = await Task.WhenAll(Task.Run(RunReviewAsync), Task.Run(RunWithdrawAsync));
            rwResults.Count(r => r.Succeeded).Should().Be(1);
            rwResults.Count(r => !r.Succeeded).Should().Be(1);

            await using var finalCtx = CreatePgCtx();
            var finalProof = await finalCtx.TransferProofs.AsNoTracking().SingleAsync(p => p.Id == proofId);
            finalProof.Version.Should().Be(3);
            finalProof.ProofStatus.Should().BeOneOf(ProofStatus.APPROVED, ProofStatus.WITHDRAWN);
            (await finalCtx.TransferProofReviewEvents.CountAsync(e => e.TransferProofId == proofId)).Should().Be(2);
        }
        finally
        {
            await using var cleanCtx = CreatePgCtx();
            cleanCtx.TransferProofReviewEvents.RemoveRange(await cleanCtx.TransferProofReviewEvents.Where(e => e.TransferProofId == proofId).ToListAsync());
            cleanCtx.TransferProofOutboxMessages.RemoveRange(await cleanCtx.TransferProofOutboxMessages.Where(m => m.TradeId == tradeId).ToListAsync());
            cleanCtx.TransferProofs.RemoveRange(await cleanCtx.TransferProofs.Where(p => p.Id == proofId).ToListAsync());
            cleanCtx.SimTransfers.RemoveRange(await cleanCtx.SimTransfers.Where(s => s.TradeTransactionId == tradeId).ToListAsync());
            cleanCtx.TradeTransactions.RemoveRange(await cleanCtx.TradeTransactions.Where(t => t.Id == tradeId).ToListAsync());
            cleanCtx.Auctions.RemoveRange(await cleanCtx.Auctions.Where(a => a.Id == auctionId).ToListAsync());
            cleanCtx.SimNumbers.RemoveRange(await cleanCtx.SimNumbers.Where(s => s.Id == simId).ToListAsync());
            cleanCtx.PhonePrefixes.RemoveRange(await cleanCtx.PhonePrefixes.Where(p => p.Id == prefixId).ToListAsync());
            cleanCtx.SimCarriers.RemoveRange(await cleanCtx.SimCarriers.Where(c => c.Id == carrierId).ToListAsync());
            var userIds = new[] { staffA, staffB, sellerId, buyerId };
            cleanCtx.UserAccounts.RemoveRange(await cleanCtx.UserAccounts.Where(u => userIds.Contains(u.Id)).ToListAsync());
            await cleanCtx.SaveChangesAsync();
        }
    }

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")))
            {
                Skip = "Chưa cấu hình TRUSTSIM_TEST_POSTGRES_CONNECTION để chạy PostgreSQL concurrency integration test.";
            }
        }
    }

    /* ═══════════════════════════════════════════════════════════════════
       HELPERS
       ═══════════════════════════════════════════════════════════════════ */

    private static TestTrustSimDbContext CreateInMemoryContext(string dbName)
    {
        var opts = new DbContextOptionsBuilder<TrustSimDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new TestTrustSimDbContext(opts);
    }

    private static IUnitOfWork BuildInMemoryUow(TrustSimDbContext ctx)
    {
        var tradeRepo = new TradeTransactionRepository(ctx);
        var reviewRepo = new TransferProofReviewRepository(ctx);
        var userRepo = new UserAccountRepository(ctx);
        var notifRepo = new NotificationRepository(ctx);

        var uow = new Mock<IUnitOfWork>();
        uow.SetupGet(x => x.TradeTransactions).Returns(tradeRepo);
        uow.SetupGet(x => x.TransferProofReviews).Returns(reviewRepo);
        uow.SetupGet(x => x.Users).Returns(userRepo);
        uow.SetupGet(x => x.Notifications).Returns(notifRepo);
        uow.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => ctx.SaveChangesAsync(ct));
        uow.Setup(x => x.ClearChangeTracker()).Callback(() => ctx.ChangeTracker.Clear());
        uow.Setup(x => x.BeginTransactionAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        uow.Setup(x => x.CommitTransactionAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        uow.Setup(x => x.RollbackTransactionAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return uow.Object;
    }

    internal static UserAccount CreateUser(Guid id, string username, string fullName, UserRole role)
    {
        return new UserAccount
        {
            Id = id,
            UserName = username,
            Email = $"{username}@trustsim.vn",
            Role = role,
            IsActive = true,
            UserProfile = new UserProfile
            {
                Id = Guid.NewGuid(),
                UserAccountId = id,
                FullName = fullName,
                VerificationStatus = VerificationStatus.VERIFIED
            }
        };
    }

    private static async Task<(Guid ProofId, Guid TradeId, Guid SellerId, Guid BuyerId, Guid AdminId, Guid ConsultantId, Guid AuctionId)>
        SeedBasicProofFixtureAsync(string dbName, DateTime now)
    {
        var adminId = Guid.NewGuid();
        var consultantId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();

        await using var ctx = CreateInMemoryContext(dbName);
        ctx.UserAccounts.AddRange(
            CreateUser(adminId, "admin_a", "Quản trị viên A", UserRole.ADMIN),
            CreateUser(consultantId, "consultant_b", "Tư vấn viên B", UserRole.CONSULTANT),
            CreateUser(sellerId, "seller_u", "Người bán U", UserRole.USER),
            CreateUser(buyerId, "buyer_u", "Người mua U", UserRole.USER));

        var (proofId, tradeId, auctionId) = SeedTradeWithProof(
            ctx, sellerId, buyerId, "TRD-REV-001", "AUC-REV-001", "0988777666",
            ProofStatus.PENDING, assignedTo: null, dueAt: null, isPriority: false, createdAt: now);

        await ctx.SaveChangesAsync();
        return (proofId, tradeId, sellerId, buyerId, adminId, consultantId, auctionId);
    }

    internal static (Guid ProofId, Guid TradeId, Guid AuctionId) SeedTradeWithProof(
        TrustSimDbContext ctx,
        Guid sellerId,
        Guid buyerId,
        string tradeCode,
        string auctionCode,
        string phoneNumber,
        ProofStatus proofStatus,
        Guid? assignedTo,
        DateTime? dueAt,
        bool isPriority,
        DateTime createdAt)
    {
        var carrierId = Guid.NewGuid();
        var prefixId = Guid.NewGuid();
        var simId = Guid.NewGuid();
        var auctionId = Guid.NewGuid();
        var tradeId = Guid.NewGuid();
        var simTransferId = Guid.NewGuid();
        var proofId = Guid.NewGuid();

        var carrier = new SimCarrier { Id = carrierId, CarrierName = "Viettel", CarrierCode = $"VT-{carrierId.ToString("N")[..6]}" };
        var prefix = new PhonePrefix { Id = prefixId, SimCarrierId = carrierId, SimCarrier = carrier };
        var sim = new SimNumber { Id = simId, PhoneNumber = phoneNumber, PhonePrefixId = prefixId, PhonePrefix = prefix };
        var auction = new AuctionEntity
        {
            Id = auctionId,
            AuctionCode = auctionCode,
            AuthorId = sellerId,
            SimNumberId = simId,
            CurrentPrice = 10_000_000m
        };
        var simTransfer = new SimTransfer
        {
            Id = simTransferId,
            TradeTransactionId = tradeId,
            SimTransferStatus = proofStatus == ProofStatus.PENDING ? SimTransferStatus.SELLER_PROOF_SUBMITTED : SimTransferStatus.PENDING_BUYER_ACTION
        };
        var trade = new TradeTransaction
        {
            Id = tradeId,
            AuctionId = auctionId,
            SimNumberId = simId,
            SellerId = sellerId,
            BuyerId = buyerId,
            TradeTransactionCode = tradeCode,
            TradeTransactionStatus = TradeTransactionStatus.PendingTransfer,
            SimTransfer = simTransfer
        };
        var proof = new TransferProof
        {
            Id = proofId,
            AuctionId = auctionId,
            SimTransferId = simTransferId,
            SubmittedByUserId = sellerId,
            ProofType = TransferProofType.SELLER_HANDOVER,
            ProofStatus = proofStatus,
            AssignedToUserId = assignedTo,
            ClaimedAt = assignedTo.HasValue ? createdAt : null,
            ReviewDueAt = dueAt,
            IsPriority = isPriority,
            PriorityReason = isPriority ? "Ưu tiên xử lý" : null,
            PrioritySetAt = isPriority ? createdAt : null,
            Version = 1,
            CreatedDate = createdAt,
            UpdatedDate = createdAt
        };
        proof.AddImage(new TransferProofImage
        {
            Id = Guid.NewGuid(),
            TransferProofId = proofId,
            ImageUrl = "https://cdn.trustsim.vn/proofs/sample.jpg",
            FileName = "sample.jpg",
            ContentType = "image/jpeg",
            SortOrder = 0
        });

        ctx.SimCarriers.Add(carrier);
        ctx.PhonePrefixes.Add(prefix);
        ctx.SimNumbers.Add(sim);
        ctx.Auctions.Add(auction);
        ctx.TradeTransactions.Add(trade);
        ctx.TransferProofs.Add(proof);
        return (proofId, tradeId, auctionId);
    }
}
