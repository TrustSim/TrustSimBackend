using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;
using TrustSimBackend.Tests.Common;
using Xunit;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Tests.UnitTests.Auctions;

/// <summary>
/// Unit tests verifying that all 5 DelayJob handlers acquire IAuctionSettlementScopeFactory
/// before DB reads/writes and emit notifications/cache invalidation only after CommitAsync.
/// </summary>
public class DelayJobSettlementScopeTests
{
    private static LedgerJournal DummyJournal(LedgerTransactionType type) => new()
    {
        Id = Guid.NewGuid(),
        JournalCode = $"JRN-TEST-{Guid.NewGuid():N}",
        TransactionType = type,
        Status = JournalStatus.POSTED,
        PostedAt = DateTime.UtcNow
    };

    private static (Mock<IAuctionSettlementScopeFactory> Factory, Mock<IAuctionSettlementScope> Scope, List<string> Events) CreateOrderedScopeMocks()
    {
        var events = new List<string>();
        var scope = new Mock<IAuctionSettlementScope>();
        scope.Setup(s => s.CommitAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("COMMIT"))
            .Returns(Task.CompletedTask);
        scope.Setup(s => s.DisposeAsync())
            .Callback(() => events.Add("DISPOSE"))
            .Returns(ValueTask.CompletedTask);

        var factory = new Mock<IAuctionSettlementScopeFactory>();
        factory.Setup(f => f.BeginAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("BEGIN"))
            .ReturnsAsync(scope.Object);

        return (factory, scope, events);
    }

    private static Mock<ILedgerService> CreateMockLedger(List<string>? events = null)
    {
        var mockLedger = new Mock<ILedgerService>();
        mockLedger.Setup(l => l.PostAuctionDepositForfeitedWithCompensationAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => events?.Add("LEDGER"))
            .ReturnsAsync(DummyJournal(LedgerTransactionType.AUCTION_DEPOSIT_FORFEITED));
        mockLedger.Setup(l => l.PostAuctionDepositReleaseAsync(
                It.IsAny<Guid>(), It.IsAny<decimal>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => events?.Add("LEDGER"))
            .ReturnsAsync(DummyJournal(LedgerTransactionType.AUCTION_DEPOSIT_RELEASED));
        mockLedger.Setup(l => l.PostSellerListingDepositReleaseAsync(
                It.IsAny<Guid>(), It.IsAny<decimal>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => events?.Add("LEDGER"))
            .ReturnsAsync(DummyJournal(LedgerTransactionType.SELLER_LISTING_DEPOSIT_RELEASED));
        return mockLedger;
    }

    private static Mock<INotificationService> CreateTrackedNotificationMock(List<string> events)
    {
        var mockNotif = new Mock<INotificationService>();
        mockNotif.Setup(n => n.SendNotificationAsync(
                It.IsAny<Guid>(),
                It.IsAny<NotificationType>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<object?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("NOTIFY"))
            .ReturnsAsync(new Notification());
        return mockNotif;
    }

    [Fact]
    public async Task SettlementDeadlineJobHandler_PaymentDeadline_CommitsScopeBeforeSendingNotifications()
    {
        await using var context = TestTrustSimDbContext.CreateInMemory();
        var (scopeFactory, scope, events) = CreateOrderedScopeMocks();
        var mockLedger = CreateMockLedger(events);
        var mockNotif = CreateTrackedNotificationMock(events);
        var mockNotifier = new Mock<IAuctionRealtimeNotifier>();
        mockNotifier.Setup(n => n.NotifyAuctionFailedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("REALTIME"))
            .Returns(Task.CompletedTask);

        var seller = new UserAccount { Id = Guid.NewGuid(), UserName = "seller_sd", Email = "seller_sd@test.local" };
        var winnerUser = new UserAccount { Id = Guid.NewGuid(), UserName = "winner_sd", Email = "winner_sd@test.local" };
        var sellerWallet = new Wallet { Id = Guid.NewGuid(), UserAccountId = seller.Id, AvailableBalance = 0m, WalletStatus = WalletStatus.ACTIVE };
        var winnerWallet = new Wallet { Id = Guid.NewGuid(), UserAccountId = winnerUser.Id, AvailableBalance = 0m, LockedBalance = 100_000m, WalletStatus = WalletStatus.ACTIVE };

        var carrier = new SimCarrier { Id = Guid.NewGuid(), CarrierCode = "VT", CarrierName = "Viettel" };
        var prefix = new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "098", SimCarrierId = carrier.Id, SimCarrier = carrier };
        var sim = new SimNumber { Id = Guid.NewGuid(), PhoneNumber = "0980000111", PhonePrefixId = prefix.Id, PhonePrefix = prefix, SimStatus = SimStatus.IN_AUCTION };

        var auctionId = Guid.NewGuid();
        var rule = new AuctionRule { Id = Guid.NewGuid(), AuctionId = auctionId, SellerDepositAmount = 0m, PaymentGracePeriodMinutes = 60 };
        var auction = new AuctionEntity
        {
            Id = auctionId,
            AuctionCode = "AUC-SD-01",
            AuthorId = seller.Id,
            SimNumberId = sim.Id,
            AuctionRule = rule,
            SimNumber = sim,
            AuctionStatus = AuctionStatus.END,
            StartingPrice = 1_000_000m,
            CurrentPrice = 1_000_000m,
            ReservePrice = 1_000_000m
        };
        var winnerParticipant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            UserAccountId = winnerUser.Id,
            UserAccount = winnerUser,
            Status = ParticipantStatus.WON
        };
        var deposit = new AuctionDeposit
        {
            Id = Guid.NewGuid(),
            ParticipantId = winnerParticipant.Id,
            DepositCode = "DEP-SD-01",
            DepositAmount = 100_000m,
            DepositType = DepositType.INITIAL,
            DepositStatus = DepositStatus.LOCKED
        };
        var result = new AuctionResult
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            WinnerId = winnerParticipant.Id,
            FinalPrice = 1_000_000m,
            AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT
        };

        await context.Users.AddRangeAsync(seller, winnerUser);
        await context.Wallets.AddRangeAsync(sellerWallet, winnerWallet);
        await context.SimCarriers.AddAsync(carrier);
        await context.PhonePrefixes.AddAsync(prefix);
        await context.SimNumbers.AddAsync(sim);
        await context.AuctionRules.AddAsync(rule);
        await context.Auctions.AddAsync(auction);
        await context.AuctionParticipants.AddAsync(winnerParticipant);
        await context.AuctionDeposits.AddAsync(deposit);
        await context.AuctionResults.AddAsync(result);
        await context.SaveChangesAsync();

        var handler = new SettlementDeadlineJobHandler(
            context,
            mockNotifier.Object,
            mockLedger.Object,
            Mock.Of<IAuctionDelayQueueService>(),
            new SellerListingDepositHelper(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            NullLogger<SettlementDeadlineJobHandler>.Instance,
            Options.Create(new AuctionDefaultSettings()),
            mockNotif.Object,
            scopeFactory.Object);

        await handler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.PAYMENT_DEADLINE,
            ExecuteAt = DateTime.UtcNow
        }, CancellationToken.None);

        scopeFactory.Verify(f => f.BeginAsync(auction.Id, It.IsAny<CancellationToken>()), Times.Once);
        scope.Verify(s => s.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        events.IndexOf("BEGIN").Should().Be(0);
        events.IndexOf("LEDGER").Should().BeGreaterThan(events.IndexOf("BEGIN"));
        events.IndexOf("COMMIT").Should().BeLessThan(events.IndexOf("NOTIFY"));
        events.IndexOf("NOTIFY").Should().BeGreaterThan(events.IndexOf("DISPOSE"));
    }

    [Fact]
    public async Task SettlementDeadlineJobHandler_WhenAlreadySettled_DisposesScopeWithoutCommit()
    {
        await using var context = TestTrustSimDbContext.CreateInMemory();
        var (scopeFactory, scope, _) = CreateOrderedScopeMocks();

        var handler = new SettlementDeadlineJobHandler(
            context,
            Mock.Of<IAuctionRealtimeNotifier>(),
            CreateMockLedger().Object,
            Mock.Of<IAuctionDelayQueueService>(),
            new SellerListingDepositHelper(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            NullLogger<SettlementDeadlineJobHandler>.Instance,
            Options.Create(new AuctionDefaultSettings()),
            Mock.Of<INotificationService>(),
            scopeFactory.Object);

        await handler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = Guid.NewGuid(),
            JobType = AuctionDelayJobTypes.PAYMENT_DEADLINE,
            ExecuteAt = DateTime.UtcNow
        }, CancellationToken.None);

        scopeFactory.Verify(f => f.BeginAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        scope.Verify(s => s.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        scope.Verify(s => s.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task SettlementDeadlineJobHandler_SellerDecisionDeadline_CommitsBeforeRunnerUpRefundNotification()
    {
        await using var context = TestTrustSimDbContext.CreateInMemory();
        var (scopeFactory, _, events) = CreateOrderedScopeMocks();
        var mockLedger = CreateMockLedger(events);
        var mockNotif = CreateTrackedNotificationMock(events);

        var seller = new UserAccount { Id = Guid.NewGuid(), UserName = "seller_dec", Email = "seller_dec@test.local" };
        var runnerUpUser = new UserAccount { Id = Guid.NewGuid(), UserName = "runner_dec", Email = "runner_dec@test.local" };
        var runnerWallet = new Wallet { Id = Guid.NewGuid(), UserAccountId = runnerUpUser.Id, AvailableBalance = 0m, LockedBalance = 50_000m, WalletStatus = WalletStatus.ACTIVE };

        var carrier = new SimCarrier { Id = Guid.NewGuid(), CarrierCode = "VT", CarrierName = "Viettel" };
        var prefix = new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "098", SimCarrierId = carrier.Id, SimCarrier = carrier };
        var sim = new SimNumber { Id = Guid.NewGuid(), PhoneNumber = "0980000222", PhonePrefixId = prefix.Id, PhonePrefix = prefix, SimStatus = SimStatus.IN_AUCTION };
        var auctionId = Guid.NewGuid();
        var rule = new AuctionRule { Id = Guid.NewGuid(), AuctionId = auctionId, SellerDepositAmount = 0m };
        var auction = new AuctionEntity
        {
            Id = auctionId,
            AuctionCode = "AUC-SD-02",
            AuthorId = seller.Id,
            SimNumberId = sim.Id,
            AuctionRule = rule,
            SimNumber = sim,
            AuctionStatus = AuctionStatus.END
        };
        var runnerParticipant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            UserAccountId = runnerUpUser.Id,
            UserAccount = runnerUpUser,
            Status = ParticipantStatus.RUNNER_UP
        };
        var runnerDeposit = new AuctionDeposit
        {
            Id = Guid.NewGuid(),
            ParticipantId = runnerParticipant.Id,
            DepositCode = "DEP-DEC-01",
            DepositAmount = 50_000m,
            DepositType = DepositType.INITIAL,
            DepositStatus = DepositStatus.LOCKED
        };
        var result = new AuctionResult
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            RunnerUpParticipantId = runnerParticipant.Id,
            AuctionResultStatus = AuctionResultStatus.PENDING_SELLER_CONFIRMATION
        };

        await context.Users.AddRangeAsync(seller, runnerUpUser);
        await context.Wallets.AddAsync(runnerWallet);
        await context.SimCarriers.AddAsync(carrier);
        await context.PhonePrefixes.AddAsync(prefix);
        await context.SimNumbers.AddAsync(sim);
        await context.AuctionRules.AddAsync(rule);
        await context.Auctions.AddAsync(auction);
        await context.AuctionParticipants.AddAsync(runnerParticipant);
        await context.AuctionDeposits.AddAsync(runnerDeposit);
        await context.AuctionResults.AddAsync(result);
        await context.SaveChangesAsync();

        var handler = new SettlementDeadlineJobHandler(
            context,
            Mock.Of<IAuctionRealtimeNotifier>(),
            mockLedger.Object,
            Mock.Of<IAuctionDelayQueueService>(),
            new SellerListingDepositHelper(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            NullLogger<SettlementDeadlineJobHandler>.Instance,
            Options.Create(new AuctionDefaultSettings()),
            mockNotif.Object,
            scopeFactory.Object);

        await handler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.SELLER_DECISION_DEADLINE,
            ExecuteAt = DateTime.UtcNow
        }, CancellationToken.None);

        events.Should().ContainInOrder("BEGIN", "LEDGER", "COMMIT", "DISPOSE", "NOTIFY");
    }

    [Fact]
    public async Task AuctionEndJobHandler_DutchPriceDropJobHandler_PreWarmHandler_And_TradeSigningHandler_UseSettlementScopeBeforeNotify()
    {
        await using var context = TestTrustSimDbContext.CreateInMemory();
        var (scopeFactory, scope, events) = CreateOrderedScopeMocks();
        var mockLedger = CreateMockLedger(events);
        var mockNotif = CreateTrackedNotificationMock(events);
        var mockRedis = new Mock<IRedisAuctionCacheService>();
        mockRedis.Setup(r => r.EvictAuctionCacheWithTtlAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("REDIS_EVICT"))
            .Returns(Task.CompletedTask);
        mockRedis.Setup(r => r.InvalidateAuctionCacheAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("REDIS_INVALIDATE"))
            .Returns(Task.CompletedTask);

        var seller = new UserAccount { Id = Guid.NewGuid(), UserName = "seller_all", Email = "seller_all@test.local" };
        var buyer = new UserAccount { Id = Guid.NewGuid(), UserName = "buyer_all", Email = "buyer_all@test.local" };
        var sellerWallet = new Wallet { Id = Guid.NewGuid(), UserAccountId = seller.Id, AvailableBalance = 0m, WalletStatus = WalletStatus.ACTIVE };
        var buyerWallet = new Wallet { Id = Guid.NewGuid(), UserAccountId = buyer.Id, AvailableBalance = 0m, LockedBalance = 100_000m, WalletStatus = WalletStatus.ACTIVE };

        var carrier = new SimCarrier { Id = Guid.NewGuid(), CarrierCode = "VT", CarrierName = "Viettel" };
        var prefix = new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "098", SimCarrierId = carrier.Id, SimCarrier = carrier };
        var sim = new SimNumber { Id = Guid.NewGuid(), PhoneNumber = "0980000333", PhonePrefixId = prefix.Id, PhonePrefix = prefix, SimStatus = SimStatus.IN_AUCTION };
        var auctionId = Guid.NewGuid();
        var rule = new AuctionRule { Id = Guid.NewGuid(), AuctionId = auctionId, SellerDepositAmount = 0m, DutchDecreaseAmount = 100_000m, DutchDecreaseIntervalSeconds = 60 };
        var auction = new AuctionEntity
        {
            Id = auctionId,
            AuctionCode = "AUC-ALL-01",
            AuthorId = seller.Id,
            SimNumberId = sim.Id,
            AuctionRule = rule,
            SimNumber = sim,
            AuctionType = AuctionType.DUTCH,
            AuctionStatus = AuctionStatus.ACTIVE,
            StartingPrice = 1_000_000m,
            CurrentPrice = 900_000m,
            ReservePrice = 800_000m,
            StartAt = DateTime.UtcNow.AddMinutes(-5),
            EndAt = DateTime.UtcNow.AddMinutes(-1)
        };
        var participant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            UserAccountId = buyer.Id,
            UserAccount = buyer,
            Status = ParticipantStatus.DEPOSIT_PAID
        };
        var deposit = new AuctionDeposit
        {
            Id = Guid.NewGuid(),
            ParticipantId = participant.Id,
            DepositCode = "DEP-ALL-01",
            DepositAmount = 100_000m,
            DepositType = DepositType.INITIAL,
            DepositStatus = DepositStatus.LOCKED
        };
        var trade = new TradeTransaction
        {
            Id = Guid.NewGuid(),
            TradeTransactionCode = "TRD-SIGN-01",
            AuctionId = auction.Id,
            BuyerId = buyer.Id,
            SellerId = seller.Id,
            SimNumberId = sim.Id,
            TradeTransactionStatus = TradeTransactionStatus.PendingSignature,
            TransferContract = new TransferContract
            {
                Id = Guid.NewGuid(),
                ContractStatus = ContractStatus.PARTIALLY_SIGNED,
                DigitalSignatures =
                {
                    new DigitalSignature { Id = Guid.NewGuid(), SignatureRole = SignatureRole.BUYER }
                }
            }
        };

        await context.Users.AddRangeAsync(seller, buyer);
        await context.Wallets.AddRangeAsync(sellerWallet, buyerWallet);
        await context.SimCarriers.AddAsync(carrier);
        await context.PhonePrefixes.AddAsync(prefix);
        await context.SimNumbers.AddAsync(sim);
        await context.AuctionRules.AddAsync(rule);
        await context.Auctions.AddAsync(auction);
        await context.AuctionParticipants.AddAsync(participant);
        await context.AuctionDeposits.AddAsync(deposit);
        await context.TradeTransactions.AddAsync(trade);
        await context.SaveChangesAsync();

        // 1. DutchPriceDropJobHandler (unsold closure -> refund deposit & notify after commit)
        var dutchHandler = new DutchPriceDropJobHandler(
            context,
            Mock.Of<IAuctionRealtimeNotifier>(),
            mockLedger.Object,
            Mock.Of<IAuctionDelayQueueService>(),
            new SellerListingDepositHelper(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            mockRedis.Object,
            mockNotif.Object,
            scopeFactory.Object);

        await dutchHandler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.DUTCH_PRICE_DROP,
            ExecuteAt = DateTime.UtcNow
        }, CancellationToken.None);

        events.Should().ContainInOrder("BEGIN", "LEDGER", "COMMIT", "DISPOSE", "REDIS_EVICT", "NOTIFY");

        // 2. AuctionEndJobHandler (re-activate auction with 0 bids -> release remaining deposit & notify after commit)
        events.Clear();
        auction.AuctionStatus = AuctionStatus.ACTIVE;
        auction.AuctionType = AuctionType.ENGLISH;
        participant.Status = ParticipantStatus.DEPOSIT_PAID;
        deposit.DepositStatus = DepositStatus.LOCKED;
        await context.SaveChangesAsync();

        var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var endHandler = new AuctionEndJobHandler(
            context,
            Mock.Of<IAuctionRealtimeNotifier>(),
            mockLedger.Object,
            Mock.Of<IAuctionDelayQueueService>(),
            new SellerListingDepositHelper(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AuctionEndJobHandler>.Instance,
            Options.Create(new AuctionDefaultSettings()),
            mockRedis.Object,
            mockNotif.Object,
            scopeFactory.Object);

        await endHandler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.AUCTION_END,
            ExecuteAt = DateTime.UtcNow
        }, CancellationToken.None);

        events.Should().ContainInOrder("BEGIN", "LEDGER", "COMMIT", "DISPOSE", "REDIS_EVICT", "NOTIFY");

        // 3. AuctionPreWarmAndStartJobHandler (SCHEDULE with 0 valid participants -> cancel & notify after commit)
        events.Clear();
        auction.AuctionStatus = AuctionStatus.SCHEDULE;
        context.AuctionResults.RemoveRange(context.AuctionResults);
        context.AuctionParticipants.RemoveRange(context.AuctionParticipants);
        await context.SaveChangesAsync();

        var startHandler = new AuctionPreWarmAndStartJobHandler(
            context,
            Mock.Of<IAuctionRealtimeNotifier>(),
            mockLedger.Object,
            Mock.Of<IAuctionDelayQueueService>(),
            new SellerListingDepositHelper(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            NullLogger<AuctionPreWarmAndStartJobHandler>.Instance,
            mockRedis.Object,
            mockNotif.Object,
            scopeFactory.Object);

        await startHandler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.AUCTION_START,
            ExecuteAt = DateTime.UtcNow
        }, CancellationToken.None);

        events.Should().ContainInOrder("BEGIN", "COMMIT", "DISPOSE", "REDIS_INVALIDATE", "NOTIFY");

        // 4. TradeDeadlineJobHandler (SIGNING_DEADLINE auto-enforce -> notify after scope release)
        events.Clear();
        var tradeHandler = new TradeDeadlineJobHandler(
            context,
            mockLedger.Object,
            new SellerListingDepositHelper(NullLogger<SellerListingDepositHelper>.Instance, Options.Create(new AuctionDefaultSettings())),
            NullLogger<TradeDeadlineJobHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            notificationService: mockNotif.Object,
            settlementScopes: scopeFactory.Object);

        await tradeHandler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.SIGNING_DEADLINE,
            ExtraData = trade.Id.ToString(),
            ExecuteAt = DateTime.UtcNow
        }, CancellationToken.None);

        events.Should().ContainInOrder("BEGIN", "DISPOSE", "NOTIFY");
        scopeFactory.Verify(f => f.BeginAsync(auction.Id, It.IsAny<CancellationToken>()), Times.Exactly(4));
        scope.Verify(s => s.CommitAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }
}
