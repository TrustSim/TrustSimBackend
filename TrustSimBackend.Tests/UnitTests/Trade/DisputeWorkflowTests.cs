using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Services;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class DisputeWorkflowTests
{
    private sealed class TestDb(DbContextOptions<TrustSimDbContext> options) : TrustSimDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Ignore<TrustSimBackend.Domain.Entities.Ai.DocumentChunk>();
        }
    }
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly Guid Buyer = Guid.NewGuid(), Seller = Guid.NewGuid(), Staff = Guid.NewGuid(), Admin = Guid.NewGuid(), Other = Guid.NewGuid();
        public readonly TrustSimDbContext Db = new TestDb(new DbContextOptionsBuilder<TrustSimDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        public readonly Mock<ICurrentUserService> User = new();
        public readonly Mock<ISystemClock> Clock = new();
        public readonly DateTime Now = new(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc);
        public TradeTransaction Trade = null!;
        public DisputeWorkflowService Service => new(Db, User.Object, Clock.Object, Options.Create(new DisputeReviewSettings()));
        public async Task Init()
        {
            Clock.SetupGet(x => x.UtcNow).Returns(() => Now);
            foreach (var (id, role) in new[] { (Buyer, UserRole.USER), (Seller, UserRole.USER), (Staff, UserRole.CONSULTANT), (Admin, UserRole.ADMIN), (Other, UserRole.USER) })
                Db.UserAccounts.Add(new() { Id = id, UserName = id.ToString(), Email = id + "@test.local", Role = role });
            Trade = new() { Id = Guid.NewGuid(), BuyerId = Buyer, SellerId = Seller, AuctionId = Guid.NewGuid(),
                TradeTransactionCode = "TEST-DISPUTE", TradeTransactionStatus = TradeTransactionStatus.PendingTransfer,
                TransferDeadline = Now.AddHours(5), LiquidationDeadline = Now.AddHours(8) };
            Db.TradeTransactions.Add(Trade); await Db.SaveChangesAsync(); As(Buyer);
        }
        public void As(Guid id, string role = "USER")
        { User.SetupGet(x => x.UserId).Returns(id); User.SetupGet(x => x.Role).Returns(role); User.SetupGet(x => x.IsAuthenticated).Returns(true); }
        public Task<DisputeViewDto> Create(Guid? key = null) => Service.CreateAsync(new(Trade.Id, "Nghi ngờ SIM không đúng thông tin cam kết", CreateRequestId: key ?? Guid.NewGuid()), default);
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    [Fact]
    public async Task Create_ShouldCommitTicketAuditHoldAndDurableNotification_WithoutChangingMoney()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create();
        d.Status.Should().Be("OPEN"); d.Hold!.IsActive.Should().BeTrue();
        (await f.Db.DisputeEvents.CountAsync()).Should().Be(2);
        (await f.Db.DisputeOutboxMessages.CountAsync()).Should().Be(1);
        (await f.Db.LedgerJournals.CountAsync()).Should().Be(0);
        (await f.Db.TradeTransactions.SingleAsync()).TradeTransactionStatus.Should().Be(TradeTransactionStatus.PendingTransfer);
    }
    [Fact]
    public async Task StrangerCannotCreateReadTimelineOrUpload_AndSellerCanRead()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create(); f.As(f.Other);
        await FluentActions.Invoking(() => f.Create()).Should().ThrowAsync<ForbiddenAccessException>();
        await FluentActions.Invoking(() => f.Service.DetailAsync(d.Id, false, default)).Should().ThrowAsync<NotFoundException>();
        await FluentActions.Invoking(() => f.Service.EventsAsync(d.Id, false, 1, 20, default)).Should().ThrowAsync<NotFoundException>();
        f.As(f.Seller); (await f.Service.DetailAsync(d.Id, false, default)).Id.Should().Be(d.Id);
        (await f.Service.ListAsync(new DisputeQueryFilter(), null, false, default)).TotalCount.Should().Be(1);
    }
    [Fact]
    public async Task IdempotentCreateAndDuplicateFromOtherParty_ShouldNotProduceAnotherTicketOrOutbox()
    {
        await using var f = new Fixture(); await f.Init(); var key = Guid.NewGuid(); var d = await f.Create(key);
        (await f.Create(key)).Id.Should().Be(d.Id);
        f.As(f.Seller); await FluentActions.Invoking(() => f.Create()).Should().ThrowAsync<DisputeStateConflictException>();
        (await f.Db.DisputeTickets.CountAsync()).Should().Be(1); (await f.Db.DisputeOutboxMessages.CountAsync()).Should().Be(1);
    }
    [Fact]
    public async Task ClaimAndResolve_ShouldEnforceAssigneeAndVersion_KeepHoldAfterConclusion()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create(); f.As(f.Staff, "CONSULTANT");
        d = await f.Service.MutateAsync(d.Id, "claim", new(d.Version), default);
        d.Status.Should().Be("INVESTIGATING"); d.ReviewDueAt.Should().Be(f.Now.AddHours(48));
        f.As(f.Admin, "ADMIN");
        await FluentActions.Invoking(() => f.Service.MutateAsync(d.Id, "resolve", new(d.Version, ResolutionStatus: "REJECTED", ResolutionNotes: "Không đủ căn cứ xác định vi phạm"), default)).Should().ThrowAsync<DisputeStateConflictException>();
        f.As(f.Staff, "CONSULTANT");
        await FluentActions.Invoking(() => f.Service.MutateAsync(d.Id, "resolve", new(1, ResolutionStatus: "REJECTED", ResolutionNotes: "Không đủ căn cứ xác định vi phạm"), default)).Should().ThrowAsync<DisputeStateConflictException>();
        d = await f.Service.MutateAsync(d.Id, "resolve", new(d.Version, ResolutionStatus: "REJECTED", ResolutionNotes: "Không đủ căn cứ xác định vi phạm"), default);
        d.Status.Should().Be("REJECTED"); d.Hold!.IsActive.Should().BeTrue();
        (await f.Db.DisputeTickets.SingleAsync()).ResolvedByAdminId.Should().BeNull();
        await FluentActions.Invoking(() => f.Service.MutateAsync(d.Id, "resolve", new(d.Version, ResolutionStatus: "REJECTED", ResolutionNotes: "Không đủ căn cứ xác định vi phạm"), default)).Should().ThrowAsync<DisputeStateConflictException>();
    }
    [Fact]
    public async Task InternalNotesAndAssignee_ShouldNeverAppearInPublicDetailsEventsOrConflict()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create(); f.As(f.Staff, "CONSULTANT");
        d = await f.Service.MutateAsync(d.Id, "claim", new(d.Version), default);
        await f.Service.MutateAsync(d.Id, "notes", new(d.Version, Reason: "Ghi chú nội bộ cần bảo mật"), default);
        f.As(f.Buyer);
        var detail = await f.Service.DetailAsync(d.Id, false, default); detail.AssignedToUserId.Should().BeNull();
        var events = await f.Service.EventsAsync(d.Id, false, 1, 100, default);
        events.Items.Should().OnlyContain(x => !x.IsInternal && x.ActorDisplayName == null);
        events.Items.Should().NotContain(x => x.Action == "NOTE_ADDED");
        await FluentActions.Invoking(() => f.Service.MutateAsync(d.Id, "claim", new(detail.Version), default)).Should().ThrowAsync<ForbiddenAccessException>();
    }
    [Fact]
    public async Task TradeWritesDuringHold_ShouldFailAndResumeShouldRestoreRemainingTimeOnce()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create();
        var trade = await f.Db.TradeTransactions.SingleAsync(); trade.TradeTransactionStatus = TradeTransactionStatus.Completed;
        await FluentActions.Invoking(() => f.Db.SaveChangesAsync()).Should().ThrowAsync<DisputeStateConflictException>();
        f.Db.ChangeTracker.Clear(); f.As(f.Admin, "ADMIN");
        d = await f.Service.MutateAsync(d.Id, "claim", new(d.Version), default);
        d = await f.Service.MutateAsync(d.Id, "resolve", new(d.Version, ResolutionStatus: "REJECTED", ResolutionNotes: "Không đủ căn cứ xác định vi phạm"), default);
        f.Clock.SetupGet(x => x.UtcNow).Returns(f.Now.AddDays(4));
        var h = await f.Service.ResumeAsync(d.Hold!.Id, new(d.Hold.Version, Reason: "Tiếp tục bàn giao sau khi xem xét"), default);
        h.IsActive.Should().BeFalse(); (await f.Db.TradeTransactions.SingleAsync()).TransferDeadline.Should().Be(f.Now.AddDays(4).AddHours(5));
        await FluentActions.Invoking(() => f.Service.ResumeAsync(h.Id, new(1, Reason: "Thử tiếp tục lần nữa"), default)).Should().ThrowAsync<DisputeStateConflictException>();
        (await f.Db.DisputeOutboxMessages.CountAsync(x => x.Action == "RESUME")).Should().Be(1);
    }
    [Fact]
    public async Task FavourBuyer_ShouldNotAllowResumeOrPretendToRefund()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create(); f.As(f.Admin, "ADMIN");
        d = await f.Service.MutateAsync(d.Id, "claim", new(d.Version), default);
        d = await f.Service.MutateAsync(d.Id, "resolve", new(d.Version, ResolutionStatus: "RESOLVED_FAVOR_BUYER", ResolutionNotes: "Xác nhận vấn đề cần xử lý giao dịch riêng"), default);
        d.Hold!.CanResume.Should().BeFalse();
        await FluentActions.Invoking(() => f.Service.ResumeAsync(d.Hold.Id, new(1, Reason: "Tiếp tục giao dịch"), default)).Should().ThrowAsync<BadRequestException>();
        (await f.Db.LedgerJournals.CountAsync()).Should().Be(0);
    }
    [Fact]
    public async Task CompletedAftercare_ShouldRespectWindow_WithoutHoldingAlreadyReleasedMoney()
    {
        await using var f = new Fixture(); await f.Init(); var t = await f.Db.TradeTransactions.SingleAsync();
        t.TradeTransactionStatus = TradeTransactionStatus.Completed; t.CompletedAt = f.Now.AddDays(-30); await f.Db.SaveChangesAsync();
        (await f.Service.EligibilityAsync(t.Id, default)).CanCreateDispute.Should().BeTrue();
        f.Clock.SetupGet(x => x.UtcNow).Returns(f.Now.AddSeconds(1));
        await FluentActions.Invoking(() => f.Create()).Should().ThrowAsync<BadRequestException>();
        f.Clock.SetupGet(x => x.UtcNow).Returns(f.Now);
        (await f.Create()).Hold.Should().BeNull();
    }
    [Fact]
    public async Task Evidence_ShouldRequireOwnership_AndIncrementVersionBlockingStaleResolve()
    {
        await using var f = new Fixture(); await f.Init();
        byte[] png = new byte[33]; new byte[] {137,80,78,71,13,10,26,10}.CopyTo(png,0);
        "IHDR"u8.CopyTo(png.AsSpan(12)); png[19] = 1; png[23] = 1;
        var file = new FormFile(new MemoryStream(png), 0, png.Length, "file", "proof.png");
        var asset = await f.Service.UploadAsync(f.Trade.Id, file, default); var d = await f.Create();
        f.As(f.Seller);
        await FluentActions.Invoking(() => f.Service.MutateAsync(d.Id, "proofs", new(d.Version, RequestId: Guid.NewGuid(), AssetIds: [asset]), default)).Should().ThrowAsync<BadRequestException>();
        f.As(f.Buyer); var key = Guid.NewGuid();
        d = await f.Service.MutateAsync(d.Id, "proofs", new(d.Version, RequestId: key, AssetIds: [asset]), default);
        d.Version.Should().Be(2);
        await f.Service.MutateAsync(d.Id, "proofs", new(1, RequestId: key, AssetIds: [asset]), default);
        (await f.Service.DetailAsync(d.Id, false, default)).Proofs.Should().HaveCount(1);
        f.As(f.Other);
        await FluentActions.Invoking(() => f.Service.ContentAsync(d.Id, asset, default)).Should().ThrowAsync<NotFoundException>();
    }
    [Fact]
    public async Task EvidenceRequest_ShouldKeepAssigneeAndHold_AndAllowReplyOnSameTicket()
    {
        await using var f = new Fixture();
        await f.Init();
        var ticket = await f.Create();
        f.As(f.Staff, "CONSULTANT");
        var claimed = await f.Service.MutateAsync(ticket.Id, "claim", new(ticket.Version), default);
        var request = new DisputeMutationRequest(claimed.Version, Reason: "Bổ sung biên nhận của nhà mạng.",
            EvidenceParty: "SELLER", EvidenceDueAt: f.Now.AddHours(2));

        f.As(f.Admin, "ADMIN");
        await FluentActions.Invoking(() => f.Service.MutateAsync(ticket.Id, "request-evidence", request, default))
            .Should().ThrowAsync<ForbiddenAccessException>();
        f.As(f.Staff, "CONSULTANT");
        await f.Service.MutateAsync(ticket.Id, "request-evidence", request, default);
        (await f.Service.FindActiveHoldTicketAsync(f.Trade.Id, default)).Should().Be(ticket.Id);

        f.As(f.Seller);
        var detail = await f.Service.DetailAsync(ticket.Id, false, default);
        detail.Status.Should().Be("INVESTIGATING");
        detail.EvidenceRequest!.Party.Should().Be("SELLER");
        detail.EvidenceRequest.IsAnswered.Should().BeFalse();
        detail.Capabilities.CanAddEvidence.Should().BeTrue();
        byte[] png = new byte[33];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(png, 0);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        png[19] = 1;
        png[23] = 1;
        var asset = await f.Service.UploadAsync(f.Trade.Id,
            new FormFile(new MemoryStream(png), 0, png.Length, "file", "proof.png"), default);
        await f.Service.MutateAsync(ticket.Id, "proofs",
            new(detail.Version, RequestId: Guid.NewGuid(), AssetIds: [asset]), default);

        f.As(f.Staff, "CONSULTANT");
        var answered = await f.Service.DetailAsync(ticket.Id, true, default);
        answered.EvidenceRequest!.IsAnswered.Should().BeTrue();
        answered.AssignedToUserId.Should().Be(f.Staff);
        answered.Hold!.IsActive.Should().BeTrue();
        answered.Capabilities.CanResolve.Should().BeTrue();
    }

    [Fact]
    public async Task QueueAndAdminReassignment_ShouldFollowCapabilitiesAndClock()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create(); f.As(f.Staff, "CONSULTANT");
        (await f.Service.ListAsync(new(), "UNASSIGNED", true, default)).TotalCount.Should().Be(1);
        d = await f.Service.MutateAsync(d.Id, "claim", new(1), default);
        (await f.Service.ListAsync(new(), "MINE", true, default)).TotalCount.Should().Be(1);
        await FluentActions.Invoking(() => f.Service.MutateAsync(d.Id, "unassign", new(d.Version, Reason: "Chuyển hồ sơ"), default)).Should().ThrowAsync<ForbiddenAccessException>();
        f.As(f.Admin, "ADMIN");
        d = await f.Service.MutateAsync(d.Id, "priority", new(d.Version, Reason: "Cần xác minh gấp", IsPriority: true), default);
        (await f.Service.ListAsync(new(), "PRIORITY", true, default)).TotalCount.Should().Be(1);
        f.Clock.SetupGet(x => x.UtcNow).Returns(f.Now.AddHours(49));
        (await f.Service.ListAsync(new(), "OVERDUE", true, default)).TotalCount.Should().Be(1);
        d = await f.Service.MutateAsync(d.Id, "reassign", new(d.Version, AssigneeUserId: f.Admin, Reason: "Quản trị tiếp nhận"), default);
        d = await f.Service.MutateAsync(d.Id, "unassign", new(d.Version, Reason: "Chờ phân công lại"), default);
        d.Status.Should().Be("OPEN"); d.ReviewDueAt.Should().BeNull();
    }
    [Fact]
    public async Task OpenDedup_AndAppendOnlyAudit_ShouldNotChangeTicketVersion()
    {
        await using var f = new Fixture(); await f.Init(); var d = await f.Create(); f.As(f.Staff, "CONSULTANT"); var key = Guid.NewGuid();
        await f.Service.MutateAsync(d.Id, "open", new(null, RequestId: key), default);
        (await f.Service.MutateAsync(d.Id, "open", new(null, RequestId: key), default)).Version.Should().Be(1);
        (await f.Db.DisputeEvents.CountAsync(x => x.Action == "OPENED")).Should().Be(1);
        var e = await f.Db.DisputeEvents.FirstAsync(); e.Reason = "altered";
        await FluentActions.Invoking(() => f.Db.SaveChangesAsync()).Should().ThrowAsync<InvalidOperationException>();
    }
}
