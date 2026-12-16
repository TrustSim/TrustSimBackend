using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Migrations;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;
using TrustSimBackend.Infrastructure.Workers.Trade;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class DisputeSettlementPostgreSqlTests
{
    private sealed class PostgreSqlFact : FactAttribute { public PostgreSqlFact() { if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION"))) Skip = "Requires isolated PostgreSQL test database."; } }
    private sealed class PostgreSqlTheory : TheoryAttribute { public PostgreSqlTheory() { if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION"))) Skip = "Requires isolated PostgreSQL test database."; } }
    private sealed class Schema : IAsyncDisposable
    {
        public readonly string Name = "dispute_finance_" + Guid.NewGuid().ToString("N");
        private readonly string connection = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        public string ConnectionString => new NpgsqlConnectionStringBuilder(connection) { SearchPath = Name + ",public", ApplicationName = Name }.ConnectionString;
        public TrustSimDbContext Context() => new(new DbContextOptionsBuilder<TrustSimDbContext>().UseNpgsql(ConnectionString,
            o => { o.UseVector(); o.ExecutionStrategy(d => new TrustSimExecutionStrategy(d)); }).Options);
        public async Task Init()
        {
            await using var c = new NpgsqlConnection(connection); await c.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{Name}\"", c); await create.ExecuteNonQueryAsync();
            await using var db = Context(); await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
        }
        public async Task<int> WaitingLocks()
        {
            await using var c = new NpgsqlConnection(connection); await c.OpenAsync();
            await using var q = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name = @name AND wait_event_type='Lock'", c);
            q.Parameters.AddWithValue("name", Name); return Convert.ToInt32(await q.ExecuteScalarAsync());
        }
        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = new NpgsqlConnection(connection); await c.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{Name}\" CASCADE", c); await drop.ExecuteNonQueryAsync();
        }
    }
    private static DisputeSettlementService Service(TrustSimDbContext db, DisputeSettlementTests.Fixture f)
    {
        var workflow = new DisputeWorkflowService(db, f.User.Object, f.Clock.Object, Options.Create(new DisputeReviewSettings()));
        return new(db, f.User.Object, f.Clock.Object, DisputeSettlementTests.Fixture.NewLedger(db),
            new(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            workflow,
            Options.Create(new PlatformFeeSettings()));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task TwoRequestsBlockedOnParentLock_ShouldPayOnce_AndReplaySameKeySafely(bool sameKey)
    {
        await using var schema = new Schema(); await schema.Init();
        await using var f = new DisputeSettlementTests.Fixture(schema.Context()); await f.Init();
        var request = f.Request(); var second = sameKey ? request : f.Request();
        await using var dbA = schema.Context(); await using var dbB = schema.Context();
        async Task<DisputeViewDto?> Run(TrustSimDbContext db, DisputeSettlementRequest r) {
            try { return await Service(db, f).SettleAsync(f.TicketId, r, default); }
            catch (DisputeStateConflictException) { return null; }
        }
        Task<DisputeViewDto?> a, b; bool overlapped;
        await using (var gate = await f.Db.Database.BeginTransactionAsync())
        {
            await f.Db.LockDisputeTradeAsync(f.TradeId, default);
            a = Task.Run(() => Run(dbA, request)); b = Task.Run(() => Run(dbB, second));
            var until = DateTime.UtcNow.AddSeconds(10);
            while (await schema.WaitingLocks() < 2 && DateTime.UtcNow < until) await Task.Delay(25);
            overlapped = await schema.WaitingLocks() >= 2;
            await gate.CommitAsync();
        }
        var result = await Task.WhenAll(a, b); overlapped.Should().BeTrue("both independent transactions must wait on the same parent lock");
        result.Count(x => x != null).Should().Be(sameKey ? 2 : 1);
        await using var check = schema.Context();
        (await check.Wallets.SingleAsync(x => x.UserAccountId == f.Seller)).AvailableBalance.Should().Be(1050);
        (await check.DisputeFinancialSettlements.CountAsync()).Should().Be(1);
        (await check.LedgerJournals.CountAsync(x => x.TransactionType == LedgerTransactionType.ESCROW_RELEASE)).Should().Be(1);
        (await check.DisputeOutboxMessages.CountAsync(x => x.Action == "SETTLED")).Should().Be(1);
        if (sameKey) result[0]!.Resolution!.Settlement!.Id.Should().Be(result[1]!.Resolution!.Settlement!.Id);
    }

    [PostgreSqlFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task FailureAfterCreditingWalletButBeforeOutbox_ShouldRollBackAllMoneyAndAudit()
    {
        await using var schema = new Schema(); await schema.Init();
        await using var f = new DisputeSettlementTests.Fixture(schema.Context()); await f.Init();
        await f.Db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_settlement_outbox() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.action = 'SETTLED' THEN RAISE EXCEPTION 'Intentional outbox failure'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER reject_settlement_outbox BEFORE INSERT ON dispute_outbox_messages
                FOR EACH ROW EXECUTE FUNCTION reject_settlement_outbox();
            """);
        await FluentActions.Invoking(() => f.Service.SettleAsync(f.TicketId, f.Request(), default)).Should().ThrowAsync<DbUpdateException>();
        await using var db = schema.Context();
        (await db.Wallets.SingleAsync(x => x.UserAccountId == f.Seller)).AvailableBalance.Should().Be(100);
        (await db.Escrows.SingleAsync()).EscrowStatus.Should().Be(EscrowStatus.HELD);
        (await db.TradeDisputeHolds.SingleAsync()).ReleasedAtUtc.Should().BeNull();
        (await db.DisputeFinancialSettlements.CountAsync()).Should().Be(0);
        (await db.DisputeEvents.AnyAsync(x => x.Action == "FINANCIALLY_SETTLED")).Should().BeFalse();
        (await db.LedgerJournals.CountAsync()).Should().Be(1);
        // Scope must not leak after failure: ordinary writes still hit the hold guard.
        await FluentActions.Invoking(() => f.Db.EnsureTradeNotHeldAsync(f.TradeId, default)).Should().ThrowAsync<DisputeStateConflictException>();
    }

    [PostgreSqlFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task MigrationAndListingDepositBatch_AndResolutionSettlementNotifications_ShouldBeDurableAndAccurate()
    {
        await using var schema = new Schema(); await schema.Init();
        await using var f = new DisputeSettlementTests.Fixture(schema.Context());
        var generator = f.Db.GetService<IMigrationsSqlGenerator>(); var migration = TrustSimBackend.Tests.Common.MigrationTestGate.RequireInitialCreate();
        foreach (var command in generator.Generate(migration.DownOperations, f.Db.Model)) await f.Db.Database.ExecuteSqlRawAsync(command.CommandText);
        foreach (var command in generator.Generate(migration.UpOperations, f.Db.Model)) await f.Db.Database.ExecuteSqlRawAsync(command.CommandText);
        await f.Init(sellerDeposit: 20, resolutionNotes: "Đã xác minh kết quả công khai: " + new string('ấ', 1900));
        var request = f.Request(); var detail = await f.Service.SettleAsync(f.TicketId, request, default);
        var entries = await f.Db.LedgerEntries.AsNoTracking().OrderBy(x => x.SequenceNumber).ToListAsync();
        entries.Select(x => x.SequenceNumber).Should().OnlyHaveUniqueItems();
        entries.Where(x => x.EntryType == LedgerEntryType.CREDIT).Sum(x => x.Amount).Should().Be(entries.Where(x => x.EntryType == LedgerEntryType.DEBIT).Sum(x => x.Amount));
        (await f.Db.Wallets.SingleAsync(x => x.UserAccountId == f.Seller)).LockedBalance.Should().Be(0);
        var notifications = new Mock<INotificationService>(); var sent = new List<(Guid User, string Title, string Content, string Metadata)>();
        notifications.Setup(x => x.TrySendIdempotentNotificationAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<NotificationType>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<object?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string key, Guid user, NotificationType type, string title, string content, string? url, string? referenceType,
                Guid? referenceId, object? metadata, bool email, CancellationToken ct) => {
                sent.Add((user, title, content, JsonSerializer.Serialize(metadata))); return Task.FromResult(true);
            });
        var queue = new Mock<IAuctionDelayQueueService>();
        var processor = new DisputeOutboxProcessor(f.Db, notifications.Object, queue.Object, f.Clock.Object, NullLogger<DisputeOutboxProcessor>.Instance);
        (await processor.ProcessAsync(default)).Should().Be(3); // CREATED, RESOLVED, SETTLED
        foreach (var party in new[] { f.Buyer, f.Seller }) {
            sent.Should().Contain(x => x.User == party && x.Title == "Khiếu nại đã có kết luận" && x.Content.Contains("người bán") && x.Content.Contains("kết quả"));
            sent.Should().Contain(x => x.User == party && x.Title.Contains("giải ngân") && x.Content.Contains("950") && x.Metadata.Contains("SELLER_PAYOUT"));
        }
        sent.Should().OnlyContain(x => x.Content.Length <= 1000 && x.Metadata.Length <= 4000);
        detail.Resolution!.FinancialStatus.Should().Be("COMPLETED");
        // A stale legacy writer cannot refund the escrow again after the hold has been released.
        await using var stale = schema.Context();
        var escrow = await stale.Escrows.SingleAsync(); escrow.EscrowStatus = EscrowStatus.REFUNDED;
        await FluentActions.Invoking(() => stale.SaveChangesAsync()).Should().ThrowAsync<DisputeStateConflictException>();
    }
}
