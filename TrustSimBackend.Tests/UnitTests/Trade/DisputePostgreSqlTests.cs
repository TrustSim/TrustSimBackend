using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore.Storage;
using System.Collections.Concurrent;
using Moq;
using Npgsql;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Migrations;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Workers.Trade;
using TrustSimBackend.Application.Features.Auction.Services;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class DisputePostgreSqlTests
{
    private sealed class PostgreSqlFact : FactAttribute
    {
        public PostgreSqlFact()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")))
                Skip = "Requires a dedicated PostgreSQL test database with pgvector and schema-creation privileges.";
        }
    }
    [PostgreSqlFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task MigrationRoundtrip_TwoConcurrentClaims_AndCreateVsCompletion_ShouldPreserveInvariants()
    {
        // A fresh private schema isolates committed transactions; never touch application tables.
        var schema = "dispute_test_" + Guid.NewGuid().ToString("N");
        var original = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        await using var admin = new NpgsqlConnection(original); await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await create.ExecuteNonQueryAsync();
        var builder = new NpgsqlConnectionStringBuilder(original) { SearchPath = schema + ",public" };
        TrustSimDbContext Context() => new(new DbContextOptionsBuilder<TrustSimDbContext>().UseNpgsql(builder.ConnectionString, o => {
            o.UseVector();
            o.ExecutionStrategy(deps => new TrustSimExecutionStrategy(deps));
        }).Options);
        var now = DateTime.UtcNow; var buyer = Guid.NewGuid(); var seller = Guid.NewGuid(); var staffA = Guid.NewGuid(); var staffB = Guid.NewGuid();
        DisputeWorkflowService Service(TrustSimDbContext db, Guid id, string role)
        {
            var user = new Mock<ICurrentUserService>(); user.SetupGet(x => x.UserId).Returns(id);
            user.SetupGet(x => x.IsAuthenticated).Returns(true); user.SetupGet(x => x.Role).Returns(role);
            var clock = new Mock<ISystemClock>(); clock.SetupGet(x => x.UtcNow).Returns(now);
            return new(db, user.Object, clock.Object, Options.Create(new DisputeReviewSettings()));
        }
        try
        {
            Guid tradeId; Guid ticketId;
            await using (var db = Context())
            {
                db.Database.CreateExecutionStrategy().RetriesOnFailure.Should().BeTrue();
                await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
                // Exercise the new migration's real SQL down/up without relying on ignored historical files.
                var generator = db.GetService<IMigrationsSqlGenerator>(); var migration = TrustSimBackend.Tests.Common.MigrationTestGate.RequireInitialCreate();
                foreach (var command in generator.Generate(migration.DownOperations, db.Model)) await db.Database.ExecuteSqlRawAsync(command.CommandText);
                foreach (var command in generator.Generate(migration.UpOperations, db.Model)) await db.Database.ExecuteSqlRawAsync(command.CommandText);
                db.UserAccounts.AddRange(TransferProofReviewQueueTests.CreateUser(buyer, "buyer", "Buyer", UserRole.USER),
                    TransferProofReviewQueueTests.CreateUser(seller, "seller", "Seller", UserRole.USER),
                    TransferProofReviewQueueTests.CreateUser(staffA, "staffA", "Staff A", UserRole.CONSULTANT),
                    TransferProofReviewQueueTests.CreateUser(staffB, "staffB", "Staff B", UserRole.CONSULTANT));
                (_, tradeId, _) = TransferProofReviewQueueTests.SeedTradeWithProof(db, seller, buyer, "PG-DISPUTE", "PG-DISPUTE-AUC", "0901999991", ProofStatus.PENDING, null, null, false, now);
                await db.SaveChangesAsync();
                var result = await Service(db, buyer, "USER").CreateAsync(new(tradeId, "Suspected misrepresentation of the SIM", CreateRequestId: Guid.NewGuid()), default);
                ticketId = result.Id;
            }
            using var barrier = new Barrier(2);
            async Task<bool> Claim(Guid actor)
            {
                await using var db = Context(); barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                try { await Service(db, actor, "CONSULTANT").MutateAsync(ticketId, "claim", new(1), default); return true; }
                catch (DisputeStateConflictException) { return false; }
            }
            var winners = await Task.WhenAll(Task.Run(() => Claim(staffA)), Task.Run(() => Claim(staffB)));
            winners.Count(x => x).Should().Be(1);
            // Failed delivery remains durable; two processors compete for the same expired lease.
            var notifications = new Mock<INotificationService>();
            var sent = new ConcurrentDictionary<string, Guid>();
            var fail = true;
            notifications.Setup(x => x.TrySendIdempotentNotificationAsync(It.IsAny<string>(), It.IsAny<Guid>(),
                It.IsAny<NotificationType>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<object?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns((string key, Guid recipient, NotificationType type, string title, string content, string? url,
                    string? referenceType, Guid? referenceId, object? metadata, bool email, CancellationToken token) => {
                    if (fail) throw new InvalidOperationException("Temporary notification outage");
                    return Task.FromResult(sent.TryAdd(key, recipient));
                });
            var outboxClock = new Mock<ISystemClock>(); var outboxNow = now;
            outboxClock.SetupGet(x => x.UtcNow).Returns(() => outboxNow);
            DisputeOutboxProcessor Processor(TrustSimDbContext db) => new(db, notifications.Object,
                Mock.Of<IAuctionDelayQueueService>(), outboxClock.Object, NullLogger<DisputeOutboxProcessor>.Instance);
            await using (var db = Context())
            {
                (await Processor(db).ProcessAsync(default)).Should().Be(0);
                (await db.DisputeOutboxMessages.SingleAsync()).Attempts.Should().Be(1);
            }
            fail = false; outboxNow = now.AddMinutes(1);
            await using (var dbA = Context())
            await using (var dbB = Context())
            {
                var counts = await Task.WhenAll(Processor(dbA).ProcessAsync(default), Processor(dbB).ProcessAsync(default));
                counts.Sum().Should().Be(1); sent.Count.Should().Be(4);
            }
            await using (var db = Context())
            {
                (await db.DisputeTickets.SingleAsync()).Version.Should().Be(2);
                (await db.DisputeEvents.CountAsync(x => x.Action == "CLAIMED")).Should().Be(1);
                var trade = await db.TradeTransactions.SingleAsync(); trade.TradeTransactionStatus = TradeTransactionStatus.Completed;
                await FluentActions.Invoking(() => db.SaveChangesAsync()).Should().ThrowAsync<DisputeStateConflictException>();
            }
            await using (var db = Context())
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                var ticket = await db.DisputeTickets.SingleAsync(); ticket.Version++;
                db.DisputeEvents.Add(new() { Id = Guid.NewGuid(), TicketId = ticketId, ActorUserId = staffA,
                    ActorDisplayName = "Rollback", Action = "TEST_ROLLBACK", TicketVersion = 3, OccurredAtUtc = now });
                await db.SaveChangesAsync(); await tx.RollbackAsync();
            }
            await using (var db = Context())
            {
                (await db.DisputeTickets.SingleAsync()).Version.Should().Be(2);
                (await db.DisputeEvents.AnyAsync(x => x.Action == "TEST_ROLLBACK")).Should().BeFalse();
                (await db.DisputeOutboxMessages.SingleAsync()).ProcessedAtUtc.Should().NotBeNull();
            }
            // Completion holds the parent lock first: create must reload after waiting and apply Completed eligibility.
            Guid secondTrade;
            await using (var db = Context())
            {
                (_, secondTrade, _) = TransferProofReviewQueueTests.SeedTradeWithProof(db, seller, buyer, "PG-DISPUTE2", "PG-DISPUTE-AUC2", "0901999992", ProofStatus.PENDING, null, null, false, now);
                db.PhonePrefixes.Local.Single().PrefixValue = "091"; await db.SaveChangesAsync();
            }
            await using (var writer = Context())
            await using (var tx = await writer.Database.BeginTransactionAsync())
            {
                await writer.LockDisputeTradeAsync(secondTrade, default);
                var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = Task.Run(async () => { await using var reader = Context();
                    // Read once before the writer commits, forcing a real stale initial snapshot.
                    await reader.TradeTransactions.SingleAsync(x => x.Id == secondTrade); read.SetResult();
                    return await Service(reader, buyer, "USER").CreateAsync(new(secondTrade, "Aftercare complaint during concurrent completion", CreateRequestId: Guid.NewGuid()), default); });
                await read.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var trade = await writer.TradeTransactions.SingleAsync(x => x.Id == secondTrade);
                trade.TradeTransactionStatus = TradeTransactionStatus.Completed; trade.CompletedAt = now;
                await writer.SaveChangesAsync(); await tx.CommitAsync();
                var result = await pending.WaitAsync(TimeSpan.FromSeconds(10)); result.Hold.Should().BeNull();
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
