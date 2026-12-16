using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Commands;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services.Financial;
using TrustSimBackend.Tests.Common;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Financial;

public class EscrowSettlementTests
{
    private static (IUnitOfWork Uow, DoubleEntryLedgerService Ledger, LedgerIntegrityVerifier Verifier) Services(TrustSimDbContext db, bool failSave = false)
    {
        var uow = new Mock<IUnitOfWork>();
        uow.SetupGet(x => x.Auctions).Returns(new AuctionRepository(db));
        uow.SetupGet(x => x.Wallets).Returns(new WalletRepository(db));
        uow.SetupGet(x => x.Bids).Returns(new BidRepository(db));
        uow.SetupGet(x => x.Escrows).Returns(new EscrowRepository(db));
        uow.SetupGet(x => x.TradeTransactions).Returns(new TradeTransactionRepository(db));
        uow.SetupGet(x => x.AuctionTransactions).Returns(new AuctionTransactionRepository(db));
        uow.SetupGet(x => x.SimNumbers).Returns(new SimNumberRepository(db));
        uow.SetupGet(x => x.LedgerJournals).Returns(new LedgerJournalRepository(db));
        uow.SetupGet(x => x.LedgerEntries).Returns(new LedgerEntryRepository(db));
        uow.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(async ct => {
            var count = await db.SaveChangesAsync(ct);
            if (failSave) throw new InvalidOperationException("Injected failure after flush, before commit");
            return count;
        });
        var signing = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        return (
            uow.Object,
            new DoubleEntryLedgerService(uow.Object, signing, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings())),
            new LedgerIntegrityVerifier(uow.Object, signing, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings())));
    }

    [Theory]
    [InlineData(0, 500000)]
    [InlineData(250000, 500000)]
    [InlineData(500000, 500000)]
    [InlineData(1000000, 500000)]
    public async Task Ledger_DepositBelowEqualOrAbovePrice_AlwaysBalancesAndReturnsExcess(decimal deposit, decimal price)
    {
        using var db = TestTrustSimDbContext.CreateInMemory();
        var (_, ledger, verifier) = Services(db);
        var user = new UserAccount { Id = Guid.NewGuid(), UserName = "buyer", Email = "buyer@test.local" };
        var wallet = new Wallet { UserAccountId = user.Id, UserAccount = user, AvailableBalance = 2000000m, LockedBalance = deposit };
        db.Wallets.Add(wallet); await db.SaveChangesAsync();
        var journal = await ledger.PostEscrowHoldAsync(wallet.Id, price, deposit, Guid.NewGuid());
        await db.SaveChangesAsync();
        wallet.AvailableBalance.Should().Be(2000000m + deposit - price);
        wallet.LockedBalance.Should().Be(0);
        journal.Entries.Where(x => x.EntryType == LedgerEntryType.DEBIT).Sum(x => x.Amount).Should().Be(journal.Entries.Where(x => x.EntryType == LedgerEntryType.CREDIT).Sum(x => x.Amount));
        journal.Entries.Single(x => x.AccountType == FinancialAccountType.PLATFORM_ESCROW).Amount.Should().Be(price);
        journal.Entries.Should().OnlyContain(x => x.Amount > 0);
        var report = await verifier.VerifyChainAsync();
        report.IsChainValid.Should().BeTrue(); report.IsSignatureValid.Should().BeTrue();
    }

    private sealed class PostgreSqlTheory : TheoryAttribute
    {
        public PostgreSqlTheory() { if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION"))) Skip = "Requires isolated PostgreSQL test database."; }
    }

    private sealed class Database : IAsyncDisposable
    {
        private readonly string source = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        private readonly string schema = "escrow_test_" + Guid.NewGuid().ToString("N");
        public readonly Guid Buyer = Guid.NewGuid(), Seller = Guid.NewGuid(), AuctionId = Guid.NewGuid();
        public TrustSimDbContext Context() => new(new DbContextOptionsBuilder<TrustSimDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(source) { SearchPath = schema + ",public" }.ConnectionString, o => { o.UseVector(); o.ExecutionStrategy(d => new TrustSimExecutionStrategy(d)); }).Options);
        public async Task Init(bool dutch, decimal deposit, decimal available = 2000000m)
        {
            await using var c = new NpgsqlConnection(source); await c.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", c); await create.ExecuteNonQueryAsync();
            await using var db = Context(); await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
            var seller = new UserAccount { Id = Seller, UserName = "seller", Email = "seller@test.local" };
            var buyer = new UserAccount { Id = Buyer, UserName = "buyer", Email = "buyer@test.local" };
            var carrier = new SimCarrier { CarrierName = "Viettel", CarrierCode = "VT" };
            var prefix = new PhonePrefix { SimCarrier = carrier, PrefixValue = "098" };
            var sim = new SimNumber { PhoneNumber = "0986888888", PhonePrefix = prefix };
            var auction = new Auction { Id = AuctionId, AuctionCode = "AUC-TEST", Author = seller, AuthorId = Seller, SimNumber = sim, AuctionType = dutch ? AuctionType.DUTCH : AuctionType.ENGLISH,
                AuctionStatus = dutch ? AuctionStatus.ACTIVE : AuctionStatus.END, StartingPrice = 500000m, CurrentPrice = 500000m, ReservePrice = 500000m,
                StartAt = DateTime.UtcNow.AddMinutes(-5), EndAt = DateTime.UtcNow.AddHours(1), RegistrationStartAt = DateTime.UtcNow.AddHours(-2), RegistrationEndAt = DateTime.UtcNow.AddHours(-1),
                AuctionRule = new AuctionRule { PaymentGracePeriodHours = 24, SigningGracePeriodMinutes = 1440 } };
            var participant = new AuctionParticipant { Auction = auction, UserAccount = buyer, Status = dutch ? ParticipantStatus.DEPOSIT_PAID : ParticipantStatus.WON, JoinedAt = DateTime.UtcNow.AddHours(-1) };
            var wallet = new Wallet { UserAccountId = Buyer, UserAccount = buyer, WalletStatus = WalletStatus.ACTIVE };
            participant.Deposits.Add(new AuctionDeposit { DepositCode = "DEP-TEST", DepositAmount = deposit, DepositStatus = DepositStatus.LOCKED,
                AuctionTransaction = new AuctionTransaction { Wallet = wallet, Auction = auction, Amount = deposit, AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK, TransactionStatus = TransactionStatus.COMPLETED, CreatedAt = DateTime.UtcNow } });
            auction.Participants.Add(participant);
            db.Auctions.Add(auction);
            db.Wallets.Add(wallet); await db.SaveChangesAsync();
            var (_, ledger, _) = Services(db);
            await ledger.PostDepositAsync(wallet.Id, available + deposit, "TEST-FUND", null); await db.SaveChangesAsync();
            await ledger.PostAuctionDepositLockAsync(wallet.Id, deposit, participant.Deposits.Single().Id); await db.SaveChangesAsync();
            if (!dutch) { db.AuctionResults.Add(new AuctionResult { AuctionId = AuctionId, WinnerId = participant.Id, FinalPrice = 500000m, InitialWinningPrice = 500000m, AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT, PaymentDeadline = DateTime.UtcNow.AddHours(1), DeterminedAt = DateTime.UtcNow }); await db.SaveChangesAsync(); }
        }
        public async ValueTask DisposeAsync()
        {
            await using var c = new NpgsqlConnection(source); await c.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", c); await drop.ExecuteNonQueryAsync();
        }
        public async Task<Guid> AddBidder()
        {
            await using var db = Context();
            var auction = await db.Auctions.SingleAsync(x => x.Id == AuctionId);
            var user = new UserAccount { Id = Guid.NewGuid(), UserName = "other-buyer", Email = "other@test.local" };
            var wallet = new Wallet { UserAccount = user, UserAccountId = user.Id, WalletStatus = WalletStatus.ACTIVE };
            var participant = new AuctionParticipant { Auction = auction, UserAccount = user, Status = ParticipantStatus.DEPOSIT_PAID, JoinedAt = DateTime.UtcNow.AddHours(-1) };
            participant.Deposits.Add(new AuctionDeposit { DepositCode = "DEP-OTHER", DepositAmount = 1000000m, DepositStatus = DepositStatus.LOCKED,
                AuctionTransaction = new AuctionTransaction { Wallet = wallet, Auction = auction, Amount = 1000000m, AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK, TransactionStatus = TransactionStatus.COMPLETED, CreatedAt = DateTime.UtcNow } });
            db.AuctionParticipants.Add(participant); db.Wallets.Add(wallet); await db.SaveChangesAsync();
            var (_, ledger, _) = Services(db);
            await ledger.PostDepositAsync(wallet.Id, 3000000m, "TEST-FUND-OTHER", null); await db.SaveChangesAsync();
            await ledger.PostAuctionDepositLockAsync(wallet.Id, 1000000m, participant.Deposits.Single().Id); await db.SaveChangesAsync();
            return user.Id;
        }
    }

    private static async Task Purchase(Database f, bool dutch, bool failSave = false, Mock<IAuctionDelayQueueService>? queue = null, Mock<INotificationService>? notifications = null, Guid? buyer = null)
    {
        await using var db = f.Context();
        var (uow, ledger, _) = Services(db, failSave);
        queue ??= new Mock<IAuctionDelayQueueService>();
        queue.Setup(x => x.CancelJobAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback(() => db.Database.CurrentTransaction.Should().BeNull()).Returns(Task.CompletedTask);
        var scope = new AuctionSettlementScopeFactory(db);
        notifications ??= new Mock<INotificationService>();
        if (dutch)
            await new AcceptDutchBuyCommandHandler(uow, scope, ledger, new Mock<IAuctionRealtimeNotifier>().Object, queue.Object, notifications.Object, new Mock<IPdfContractService>().Object, Options.Create(new AuctionDefaultSettings())).Handle(new(f.AuctionId, buyer ?? f.Buyer), default);
        else
            await new ConfirmWinnerPaymentCommandHandler(uow, scope, ledger, new Mock<IAuctionRealtimeNotifier>().Object, queue.Object, notifications.Object, new Mock<IPdfContractService>().Object, Options.Create(new AuctionDefaultSettings())).Handle(new(f.AuctionId, f.Buyer), default);
    }

    [PostgreSqlTheory]
    [InlineData(true, 250000)] [InlineData(true, 500000)] [InlineData(true, 1000000)]
    [InlineData(false, 250000)] [InlineData(false, 500000)] [InlineData(false, 1000000)]
    public async Task Purchase_UsesPriceForEscrow_RefundsExcessAndPreservesHistory(bool dutch, decimal deposit)
    {
        await using var f = new Database(); await f.Init(dutch, deposit);
        await Purchase(f, dutch);
        await using var db = f.Context();
        (await db.Wallets.SingleAsync(x => x.UserAccountId == f.Buyer)).AvailableBalance.Should().Be(2000000m + deposit - 500000m);
        (await db.Wallets.SingleAsync(x => x.UserAccountId == f.Buyer)).LockedBalance.Should().Be(0);
        (await db.Escrows.SingleAsync()).EscrowAmount.Should().Be(500000m);
        (await db.AuctionDeposits.SingleAsync()).DepositStatus.Should().Be(DepositStatus.APPLIED_TO_ESCROW);
        var history = await db.AuctionTransactions.SingleAsync(x => x.AuctionTransactionType == AuctionTransactionType.ESCROW_HOLD);
        history.BalanceBefore.Should().Be(2000000m); history.BalanceAfter.Should().Be(2000000m + deposit - 500000m);
        var (_, _, verifier) = Services(db); var chain = await verifier.VerifyChainAsync();
        chain.IsChainValid.Should().BeTrue(); chain.IsSignatureValid.Should().BeTrue();
        (await verifier.GenerateFullAuditReportAsync()).HasFraudDetected.Should().BeFalse();
    }

    [PostgreSqlTheory]
    [InlineData(true)] [InlineData(false)]
    public async Task FailureAfterFlush_RollsBackMoneyAuctionAndEscrow_WithoutExternalSideEffects(bool dutch)
    {
        await using var f = new Database(); await f.Init(dutch, 1000000m);
        var queue = new Mock<IAuctionDelayQueueService>();
        var notifications = new Mock<INotificationService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Purchase(f, dutch, true, queue, notifications));
        await using var db = f.Context();
        var wallet = await db.Wallets.SingleAsync(x => x.UserAccountId == f.Buyer);
        wallet.AvailableBalance.Should().Be(2000000m); wallet.LockedBalance.Should().Be(1000000m);
        (await db.Escrows.CountAsync()).Should().Be(0); (await db.TradeTransactions.CountAsync()).Should().Be(0);
        (await db.LedgerJournals.CountAsync()).Should().Be(2);
        (await db.Auctions.SingleAsync()).AuctionStatus.Should().Be(dutch ? AuctionStatus.ACTIVE : AuctionStatus.END);
        queue.Verify(x => x.CancelJobAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        notifications.Invocations.Should().BeEmpty();
    }

    [PostgreSqlTheory]
    [InlineData(true)] [InlineData(false)]
    public async Task ConcurrentRequestsAndRetry_CannotDoubleSettleOrRefund(bool dutch)
    {
        await using var f = new Database(); await f.Init(dutch, 1000000m);
        async Task<bool> Attempt() { try { await Purchase(f, dutch); return true; } catch (Application.Common.Exceptions.BadRequestException) { return false; } }
        var attempts = await Task.WhenAll(Attempt(), Attempt());
        attempts.Count(x => x).Should().Be(2);
        await Purchase(f, dutch);
        await using var db = f.Context();
        (await db.Escrows.CountAsync()).Should().Be(1); (await db.TradeTransactions.CountAsync()).Should().Be(1);
        (await db.LedgerJournals.CountAsync(x => x.TransactionType == LedgerTransactionType.ESCROW_HOLD)).Should().Be(1);
        (await db.Wallets.SingleAsync(x => x.UserAccountId == f.Buyer)).AvailableBalance.Should().Be(2500000m);
    }

    [PostgreSqlTheory]
    [InlineData(true)] [InlineData(false)]
    public async Task InsufficientAvailableBalance_DoesNotCreateAnEscrowOrDebitFunds(bool dutch)
    {
        await using var f = new Database(); await f.Init(dutch, 250000m, 0m);
        if (dutch) await Purchase(f, true);
        else await Assert.ThrowsAsync<Application.Common.Exceptions.BadRequestException>(() => Purchase(f, false));
        await using var db = f.Context();
        (await db.Escrows.CountAsync()).Should().Be(0);
        var wallet = await db.Wallets.SingleAsync(x => x.UserAccountId == f.Buyer);
        wallet.AvailableBalance.Should().Be(0); wallet.LockedBalance.Should().Be(250000m);
        (await db.LedgerJournals.CountAsync()).Should().Be(2);
        (await db.AuctionResults.SingleAsync()).AuctionResultStatus.Should().Be(AuctionResultStatus.PENDING_PAYMENT);
    }

    [PostgreSqlTheory]
    [InlineData(false)] [InlineData(true)]
    public async Task DutchCompetingBuyers_SettleOnce_AndRollbackLoserRefundIfSaveFails(bool failSave)
    {
        await using var f = new Database(); await f.Init(true, 1000000m);
        var other = await f.AddBidder();
        var notifications = new Mock<INotificationService>();
        if (failSave)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Purchase(f, true, true, notifications: notifications));
            notifications.Invocations.Should().BeEmpty();
        }
        else
        {
            async Task<bool> Attempt(Guid buyer) { try { await Purchase(f, true, buyer: buyer); return true; } catch (Application.Common.Exceptions.BadRequestException) { return false; } }
            (await Task.WhenAll(Attempt(f.Buyer), Attempt(other))).Count(x => x).Should().Be(1);
        }
        await using var db = f.Context();
        (await db.Escrows.CountAsync()).Should().Be(failSave ? 0 : 1);
        (await db.Wallets.SumAsync(x => x.AvailableBalance)).Should().Be(failSave ? 4000000m : 5500000m);
        (await db.Wallets.SumAsync(x => x.LockedBalance)).Should().Be(failSave ? 2000000m : 0m);
        var (_, _, verifier) = Services(db);
        (await verifier.GenerateFullAuditReportAsync()).HasFraudDetected.Should().BeFalse();
    }
}
