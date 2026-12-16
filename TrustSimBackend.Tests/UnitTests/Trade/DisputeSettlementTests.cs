using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Services.Financial;
using TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class DisputeSettlementTests
{
    internal sealed class TestDb(DbContextOptions<TrustSimDbContext> options) : TrustSimDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder m) { base.OnModelCreating(m); m.Ignore<TrustSimBackend.Domain.Entities.Ai.DocumentChunk>(); }
    }
    internal sealed class Fixture(TrustSimDbContext db) : IAsyncDisposable
    {
        public readonly TrustSimDbContext Db = db;
        public readonly Guid Buyer = Guid.NewGuid(), Seller = Guid.NewGuid(), Admin = Guid.NewGuid(), Staff = Guid.NewGuid();
        public Guid TicketId, TradeId, EscrowId;
        public readonly Mock<ICurrentUserService> User = new();
        public readonly Mock<ISystemClock> Clock = new();
        public readonly DateTime Now = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
        public DisputeWorkflowService Workflow => new(Db, User.Object, Clock.Object, Options.Create(new DisputeReviewSettings()));
        public DoubleEntryLedgerService Ledger => NewLedger(Db);
        internal static DoubleEntryLedgerService NewLedger(TrustSimDbContext db)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IWalletRepository>(new WalletRepository(db));
            services.AddSingleton<ILedgerJournalRepository>(new LedgerJournalRepository(db));
            services.AddSingleton<ILedgerEntryRepository>(new LedgerEntryRepository(db));
            services.AddSingleton<IEscrowRepository>(new EscrowRepository(db));
            var uow = new UnitOfWork(db, services.BuildServiceProvider());
            var signer = new Mock<IFinancialSigningService>();
            signer.Setup(x => x.SignHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("TEST_SIGNATURE");
            return new(uow, signer.Object, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));
        }
        public DisputeSettlementService Service => new(Db, User.Object, Clock.Object, Ledger,
            new(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            Workflow,
            Options.Create(new PlatformFeeSettings()));
        public void As(Guid actor, string role) {
            User.SetupGet(x => x.UserId).Returns(actor); User.SetupGet(x => x.Role).Returns(role); User.SetupGet(x => x.IsAuthenticated).Returns(true);
        }
        public DisputeSettlementRequest Request(string action = "SELLER_PAYOUT", Guid? id = null) => new(3, 1, id ?? Guid.NewGuid(), action,
            "Đã đối chiếu hồ sơ, thực hiện xử lý ký quỹ theo kết luận.", action == "SELLER_PAYOUT", action == "BUYER_REFUND");
        public async Task Init(string outcome = "RESOLVED_FAVOR_SELLER", bool fund = true, decimal sellerDeposit = 0, string? resolutionNotes = null)
        {
            Clock.SetupGet(x => x.UtcNow).Returns(Now);
            Db.UserAccounts.AddRange(TransferProofReviewQueueTests.CreateUser(Buyer, "buyer", "Buyer", UserRole.USER),
                TransferProofReviewQueueTests.CreateUser(Seller, "seller", "Seller", UserRole.USER),
                TransferProofReviewQueueTests.CreateUser(Admin, "admin", "Admin", UserRole.ADMIN),
                TransferProofReviewQueueTests.CreateUser(Staff, "staff", "Consultant", UserRole.CONSULTANT));
            (_, TradeId, _) = TransferProofReviewQueueTests.SeedTradeWithProof(Db, Seller, Buyer,
                "SETTLE-TEST", "SETTLE-AUC", "0901777777", ProofStatus.PENDING, null, null, false, Now);
            var trade = Db.TradeTransactions.Local.Single();
            if (sellerDeposit > 0) Db.Auctions.Local.Single().AuctionRule = new() { Id = Guid.NewGuid(), AuctionId = trade.AuctionId, SellerDepositAmount = sellerDeposit };
            trade.TransferContract = new() { Id = Guid.NewGuid(), TradeTransactionId = trade.Id, ContractStatus = ContractStatus.FULLY_SIGNED,
                DocumentUrl = "test://signed-contract", DocumentHash = new string('0', 64) };
            var buyer = new Wallet { Id = Guid.NewGuid(), UserAccountId = Buyer, AvailableBalance = 2000 };
            var seller = new Wallet { Id = Guid.NewGuid(), UserAccountId = Seller, AvailableBalance = 100 };
            Db.Wallets.AddRange(buyer, seller);
            var escrow = new Escrow { Id = Guid.NewGuid(), TradeTransactionId = trade.Id, EscrowAmount = 1000, EscrowStatus = EscrowStatus.HELD };
            EscrowId = escrow.Id; trade.Escrow = escrow;
            Db.SimOwnerships.Add(new() { Id = Guid.NewGuid(), SimNumberId = trade.SimNumberId, UserAccountId = Seller,
                OwnershipStatus = OwnershipStatus.ACTIVE, AcquistionType = AcquistionType.AUCTION_TRANSFER });
            await Db.SaveChangesAsync();
            if (fund) { await Ledger.PostEscrowHoldAsync(buyer.Id, 1000, 0, escrow.Id); await Db.SaveChangesAsync(); }
            if (sellerDeposit > 0) { await Ledger.PostSellerListingDepositLockAsync(seller.Id, sellerDeposit, trade.AuctionId); await Db.SaveChangesAsync(); }
            As(Buyer, "USER"); var d = await Workflow.CreateAsync(new(TradeId, "SIM có dấu hiệu không đúng thông tin cam kết.", CreateRequestId: Guid.NewGuid()), default);
            TicketId = d.Id; As(Staff, "CONSULTANT");
            await Workflow.MutateAsync(TicketId, "claim", new(1), default);
            await Workflow.MutateAsync(TicketId, "resolve", new(2, ResolutionStatus: outcome, ResolutionNotes: resolutionNotes ?? "Đã xác minh hồ sơ và ghi nhận kết quả giải quyết công khai."), default);
            As(Admin, "ADMIN");
        }
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
    private static Fixture InMemory() => new(new TestDb(new DbContextOptionsBuilder<TrustSimDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));

    [Fact]
    public async Task SellerPayout_ShouldCreditNetAmountAndPublishResult_AndReplayWithoutDoublePayment()
    {
        await using var f = InMemory(); await f.Init(); var request = f.Request();
        var preview = await f.Service.PreviewAsync(f.TicketId, default);
        preview.CanSettle.Should().BeTrue(); preview.EscrowAmount.Should().Be(1000); preview.PlatformFeeAmount.Should().Be(50); preview.RecipientAmount.Should().Be(950);
        var d = await f.Service.SettleAsync(f.TicketId, request, default);
        d.Resolution!.IsResolved.Should().BeTrue(); d.Resolution.FinancialStatus.Should().Be("COMPLETED");
        d.Resolution.Settlement!.RecipientAmount.Should().Be(950); d.Hold!.IsActive.Should().BeFalse();
        (await f.Db.Wallets.SingleAsync(x => x.UserAccountId == f.Seller)).AvailableBalance.Should().Be(1050);
        (await f.Db.Escrows.SingleAsync()).EscrowStatus.Should().Be(EscrowStatus.RELEASED);
        (await f.Db.TradeTransactions.SingleAsync()).TradeTransactionStatus.Should().Be(TradeTransactionStatus.Completed);
        (await f.Db.TransferProofs.SingleAsync()).ProofStatus.Should().Be(ProofStatus.PENDING, "financial adjudication must not invent proof approvals");
        var replay = await f.Service.SettleAsync(f.TicketId, request, default);
        replay.Resolution!.Settlement!.Id.Should().Be(d.Resolution.Settlement.Id);
        (await f.Db.LedgerJournals.CountAsync()).Should().Be(2);
        (await f.Db.DisputeOutboxMessages.CountAsync(x => x.Action == "SETTLED")).Should().Be(1);
        (await f.Db.DisputeEvents.CountAsync(x => x.Action == "FINANCIALLY_SETTLED")).Should().Be(1);
        f.As(f.Buyer, "USER");
        var view = await f.Workflow.DetailAsync(f.TicketId, false, default);
        view.Resolution!.Summary.Should().Contain("kết quả"); view.Resolution.Settlement!.RecipientAmount.Should().Be(950);
    }
    [Fact]
    public async Task BuyerRefund_ShouldReturnFullEscrowCancelTradeAndKeepAccurateConclusion()
    {
        await using var f = InMemory(); await f.Init("RESOLVED_FAVOR_BUYER");
        var d = await f.Service.SettleAsync(f.TicketId, f.Request("BUYER_REFUND"), default);
        d.Status.Should().Be("RESOLVED_FAVOR_BUYER"); d.Resolution!.Settlement!.PlatformFeeAmount.Should().Be(0);
        (await f.Db.Wallets.SingleAsync(x => x.UserAccountId == f.Buyer)).AvailableBalance.Should().Be(2000);
        (await f.Db.TradeTransactions.SingleAsync()).TradeTransactionStatus.Should().Be(TradeTransactionStatus.Cancelled_ByAdmin);
        (await f.Db.Escrows.SingleAsync()).EscrowStatus.Should().Be(EscrowStatus.REFUNDED);
        (await f.Db.SimNumbers.SingleAsync()).SimStatus.Should().Be(SimStatus.SUSPENDED);
    }
    [Fact]
    public async Task ConsultantAndDisabledAdminAndParticipant_ShouldNotExecuteMoney()
    {
        await using var f = InMemory(); await f.Init(); f.As(f.Staff, "CONSULTANT");
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request(), default)).Should().ThrowAsync<ForbiddenAccessException>();
        f.As(f.Buyer, "ADMIN"); (await f.Db.UserAccounts.SingleAsync(x => x.Id == f.Buyer)).Role = UserRole.ADMIN; await f.Db.SaveChangesAsync();
        await FluentActions.Invoking(() => f.Service.PreviewAsync(f.TicketId, default)).Should().ThrowAsync<ForbiddenAccessException>();
        f.As(f.Admin, "ADMIN"); (await f.Db.UserAccounts.SingleAsync(x => x.Id == f.Admin)).IsActive = false; await f.Db.SaveChangesAsync();
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request(), default)).Should().ThrowAsync<ForbiddenAccessException>();
        (await f.Db.DisputeFinancialSettlements.CountAsync()).Should().Be(0);
    }
    [Fact]
    public async Task WrongOutcomeStaleVersionFrozenWalletAndChangedReplay_ShouldBeRejected()
    {
        await using var f = InMemory(); await f.Init();
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request("BUYER_REFUND"), default)).Should().ThrowAsync<BadRequestException>();
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request() with { ExpectedVersion = 2 }, default)).Should().ThrowAsync<DisputeStateConflictException>();
        var w = await f.Db.Wallets.SingleAsync(x => x.UserAccountId == f.Seller); w.FreezeByAdmin("Đóng băng kiểm tra tranh chấp"); await f.Db.SaveChangesAsync();
        (await f.Service.PreviewAsync(f.TicketId, default)).CanSettle.Should().BeFalse();
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request(), default)).Should().ThrowAsync<BadRequestException>();
        w = await f.Db.Wallets.SingleAsync(x => x.UserAccountId == f.Seller); w.Lock("Khóa toàn phần kiểm toán"); await f.Db.SaveChangesAsync();
        (await f.Service.PreviewAsync(f.TicketId, default)).CanSettle.Should().BeFalse();
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request(), default)).Should().ThrowAsync<BadRequestException>();
        // Ví chỉ đang FROZEN do đấu giá ở phiên khác (không có [ADMIN_FREEZE]) vẫn được nhận giải ngân tranh chấp
        w = await f.Db.Wallets.SingleAsync(x => x.UserAccountId == f.Seller); w.Unlock(hasActiveAuctionOrTrade: true); await f.Db.SaveChangesAsync();
        (await f.Service.PreviewAsync(f.TicketId, default)).CanSettle.Should().BeTrue();
        var r = f.Request(); await f.Service.SettleAsync(f.TicketId, r, default);
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, r with { Reason = "Một lý do khác cho cùng mã yêu cầu" }, default)).Should().ThrowAsync<DisputeStateConflictException>();
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request(), default)).Should().ThrowAsync<DisputeStateConflictException>();
    }
    [Fact]
    public async Task MissingFundingOrMissingConfirmation_ShouldNotPay_AndResolutionShouldBePublicBeforeMoney()
    {
        await using var f = InMemory(); await f.Init(fund: false);
        var d = await f.Workflow.DetailAsync(f.TicketId, false, default);
        d.Resolution!.IsResolved.Should().BeTrue(); d.Resolution.FinancialStatus.Should().Be("PENDING_ADMIN_ACTION");
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request() with { TransferCompletedConfirmed = false }, default)).Should().ThrowAsync<BadRequestException>();
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request(), default)).Should().ThrowAsync<BadRequestException>();
        (await f.Db.DisputeFinancialSettlements.CountAsync()).Should().Be(0);
        (await f.Db.DisputeOutboxMessages.SingleAsync(x => x.Action == "RESOLVED")).PayloadJson.Should().Contain("outcome").And.Contain("summary");
    }
}
