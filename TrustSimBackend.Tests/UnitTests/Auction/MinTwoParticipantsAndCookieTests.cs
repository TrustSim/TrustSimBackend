using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Commands;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Helpers;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;
using TrustSimBackend.Tests.Common;
using Xunit;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Tests.UnitTests.Auctions;

public class MinTwoParticipantsAndCookieTests
{
    private static AuctionEntity SeedAuction(
        TestTrustSimDbContext context,
        bool requireMinTwoParticipants,
        int depositedParticipantCount,
        AuctionType auctionType = AuctionType.ENGLISH,
        AuctionStatus status = AuctionStatus.SCHEDULE,
        bool addReleasedParticipant = false)
    {
        var carrierId = Guid.NewGuid();
        var prefixId = Guid.NewGuid();
        var simId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var auctionId = Guid.NewGuid();

        var carrier = new SimCarrier { Id = carrierId, CarrierCode = "VT", CarrierName = "Viettel" };
        var prefix = new PhonePrefix { Id = prefixId, PrefixValue = "098", SimCarrierId = carrierId, SimCarrier = carrier };
        var sim = new SimNumber { Id = simId, PhoneNumber = $"098{Random.Shared.Next(1000000, 9999999)}", PhonePrefixId = prefixId, PhonePrefix = prefix, SimStatus = SimStatus.IN_AUCTION };
        var seller = new UserAccount { Id = sellerId, UserName = "seller_min2", Email = "seller_min2@test.local" };
        var sellerWallet = new Wallet
        {
            Id = Guid.NewGuid(),
            UserAccountId = sellerId,
            AvailableBalance = 100_000_000m,
            LockedBalance = 0m,
            WalletStatus = WalletStatus.ACTIVE
        };
        seller.Wallet = sellerWallet;

        var rule = new AuctionRule
        {
            Id = Guid.NewGuid(),
            AuctionId = auctionId,
            MinimumBidIncrement = 1_000_000m,
            MaxStepMultiplier = 10,
            DepositAmount = 20_000_000m,
            MarginPercentage = 0.10m,
            ExtensionThresholdSeconds = 30,
            ExtensionDurationSeconds = 30,
            MaxSnipeExtensionsPerParticipant = 3,
            DutchDecreaseAmount = 2_000_000m,
            DutchDecreaseIntervalSeconds = 60,
            RequireMinTwoParticipants = requireMinTwoParticipants,
            IsActive = true
        };

        var auction = new AuctionEntity
        {
            Id = auctionId,
            AuctionCode = $"AUC-{Guid.NewGuid():N}"[..12],
            AuctionType = auctionType,
            AuctionStatus = status,
            StartingPrice = 100_000_000m,
            CurrentPrice = 100_000_000m,
            ReservePrice = auctionType == AuctionType.DUTCH ? 50_000_000m : 0m,
            StartAt = DateTime.UtcNow.AddSeconds(-5),
            EndAt = DateTime.UtcNow.AddMinutes(30),
            RegistrationStartAt = DateTime.UtcNow.AddHours(-2),
            RegistrationEndAt = DateTime.UtcNow.AddSeconds(-5),
            AuthorId = sellerId,
            Author = seller,
            SimNumberId = simId,
            SimNumber = sim,
            AuctionRule = rule,
            LockVersion = 1,
            IsActive = true
        };

        context.SimCarriers.Add(carrier);
        context.PhonePrefixes.Add(prefix);
        context.SimNumbers.Add(sim);
        context.Users.Add(seller);
        context.Wallets.Add(sellerWallet);

        for (var i = 0; i < depositedParticipantCount; i++)
        {
            var bidderId = Guid.NewGuid();
            var bidder = new UserAccount { Id = bidderId, UserName = $"bidder_{i}", Email = $"bidder_{i}@test.local" };
            var wallet = new Wallet
            {
                Id = Guid.NewGuid(),
                UserAccountId = bidderId,
                AvailableBalance = 200_000_000m,
                LockedBalance = 20_000_000m,
                WalletStatus = WalletStatus.ACTIVE
            };
            bidder.Wallet = wallet;
            var participantId = Guid.NewGuid();
            var participant = new AuctionParticipant
            {
                Id = participantId,
                AuctionId = auctionId,
                UserAccountId = bidderId,
                UserAccount = bidder,
                Status = ParticipantStatus.DEPOSIT_PAID,
                JoinedAt = DateTime.UtcNow.AddMinutes(-10 + i),
                IsActive = true
            };
            participant.Deposits.Add(new AuctionDeposit
            {
                Id = Guid.NewGuid(),
                ParticipantId = participantId,
                DepositCode = $"DEP-{Guid.NewGuid():N}"[..12],
                DepositAmount = 20_000_000m,
                DepositType = DepositType.INITIAL,
                DepositStatus = DepositStatus.LOCKED,
                IsActive = true
            });
            auction.Participants.Add(participant);
            context.Users.Add(bidder);
            context.Wallets.Add(wallet);
        }

        if (addReleasedParticipant)
        {
            var releasedUserId = Guid.NewGuid();
            var releasedUser = new UserAccount { Id = releasedUserId, UserName = "released_user", Email = "released@test.local" };
            var releasedWallet = new Wallet
            {
                Id = Guid.NewGuid(),
                UserAccountId = releasedUserId,
                AvailableBalance = 100_000_000m,
                LockedBalance = 0m,
                WalletStatus = WalletStatus.ACTIVE
            };
            releasedUser.Wallet = releasedWallet;
            var pId = Guid.NewGuid();
            var p = new AuctionParticipant
            {
                Id = pId,
                AuctionId = auctionId,
                UserAccountId = releasedUserId,
                UserAccount = releasedUser,
                Status = ParticipantStatus.DEPOSIT_PAID,
                JoinedAt = DateTime.UtcNow.AddMinutes(-15),
                IsActive = true
            };
            p.Deposits.Add(new AuctionDeposit
            {
                Id = Guid.NewGuid(),
                ParticipantId = pId,
                DepositCode = $"DEP-{Guid.NewGuid():N}"[..12],
                DepositAmount = 20_000_000m,
                DepositType = DepositType.INITIAL,
                DepositStatus = DepositStatus.RELEASED,
                IsActive = true
            });
            auction.Participants.Add(p);
            context.Users.Add(releasedUser);
            context.Wallets.Add(releasedWallet);
        }

        context.Auctions.Add(auction);
        context.SaveChanges();
        return auction;
    }

    [Fact]
    public void AuctionActivationHelper_CountsOnlyDistinctActiveDepositedParticipants()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var auction = SeedAuction(context, requireMinTwoParticipants: true, depositedParticipantCount: 1, addReleasedParticipant: true);

        AuctionActivationHelper.GetRequiredMinimumParticipants(auction).Should().Be(2);
        AuctionActivationHelper.CountValidDepositedParticipants(auction).Should().Be(1);
        AuctionActivationHelper.HasSufficientParticipantsToStart(auction).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuctionType.ENGLISH)]
    [InlineData(AuctionType.DUTCH)]
    public async Task ActivateAuctionCommand_WhenRequireMinTwoEnabledAndOnlyOneParticipant_ThrowsBadRequest(AuctionType type)
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var auction = SeedAuction(context, requireMinTwoParticipants: true, depositedParticipantCount: 1, auctionType: type);

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.Auctions).Returns(new AuctionRepository(context));
        mockUow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(ct => context.SaveChangesAsync(ct));

        var handler = new ActivateAuctionCommandHandler(mockUow.Object, new Mock<IAuctionRealtimeNotifier>().Object);

        await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(new ActivateAuctionCommand(auction.Id), default));
        auction.AuctionStatus.Should().Be(AuctionStatus.SCHEDULE);
    }

    [Theory]
    [InlineData(AuctionType.ENGLISH)]
    [InlineData(AuctionType.DUTCH)]
    public async Task ActivateAuctionCommand_WhenRequireMinTwoDisabledAndOneParticipant_ActivatesSuccessfully(AuctionType type)
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var auction = SeedAuction(context, requireMinTwoParticipants: false, depositedParticipantCount: 1, auctionType: type);

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.Auctions).Returns(new AuctionRepository(context));
        mockUow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(ct => context.SaveChangesAsync(ct));

        var handler = new ActivateAuctionCommandHandler(mockUow.Object, new Mock<IAuctionRealtimeNotifier>().Object);

        var result = await handler.Handle(new ActivateAuctionCommand(auction.Id), default);

        result.Should().BeTrue();
        auction.AuctionStatus.Should().Be(AuctionStatus.ACTIVE);
    }

    [Fact]
    public async Task ActivateAuctionCommand_WhenRequireMinTwoEnabledAndTwoParticipants_ActivatesSuccessfully()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var auction = SeedAuction(context, requireMinTwoParticipants: true, depositedParticipantCount: 2);

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.Auctions).Returns(new AuctionRepository(context));
        mockUow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(ct => context.SaveChangesAsync(ct));

        var handler = new ActivateAuctionCommandHandler(mockUow.Object, new Mock<IAuctionRealtimeNotifier>().Object);

        var result = await handler.Handle(new ActivateAuctionCommand(auction.Id), default);

        result.Should().BeTrue();
        auction.AuctionStatus.Should().Be(AuctionStatus.ACTIVE);
    }

    [Fact]
    public async Task PreWarmAndStartJob_WhenRequireMinTwoEnabledAndOnlyOneParticipant_CancelsRefundsOnceAndIsIdempotent()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var auction = SeedAuction(context, requireMinTwoParticipants: true, depositedParticipantCount: 1);
        var participant = auction.Participants.Single();
        var participantWallet = context.Wallets.Single(w => w.UserAccountId == participant.UserAccountId);
        var deposit = participant.Deposits.Single();

        var mockNotifier = new Mock<IAuctionRealtimeNotifier>();
        var mockLedger = new Mock<ILedgerService>();
        mockLedger.Setup(l => l.PostAuctionDepositReleaseAsync(
                participantWallet.Id,
                deposit.DepositAmount,
                deposit.Id,
                It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                participantWallet.LockedBalance -= deposit.DepositAmount;
                participantWallet.AvailableBalance += deposit.DepositAmount;
            })
            .ReturnsAsync(new LedgerJournal { Id = Guid.NewGuid(), JournalCode = "JRN-TEST-001" });

        var mockDelayQueue = new Mock<IAuctionDelayQueueService>();
        var mockRedis = new Mock<IRedisAuctionCacheService>();
        var mockNotifications = new Mock<INotificationService>();
        var depositHelper = new SellerListingDepositHelper(
            NullLogger<SellerListingDepositHelper>.Instance,
            Options.Create(new AuctionDefaultSettings()));

        var handler = new AuctionPreWarmAndStartJobHandler(
            context,
            mockNotifier.Object,
            mockLedger.Object,
            mockDelayQueue.Object,
            depositHelper,
            NullLogger<AuctionPreWarmAndStartJobHandler>.Instance,
            mockRedis.Object,
            mockNotifications.Object);

        var job = new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.AUCTION_START,
            ExecuteAt = DateTime.UtcNow
        };

        await handler.HandleAsync(job, default);
        // Re-running job must be idempotent (no double-refund)
        await handler.HandleAsync(job, default);

        var refreshed = await context.Auctions.FindAsync(auction.Id);
        refreshed.Should().NotBeNull();
        refreshed!.AuctionStatus.Should().Be(AuctionStatus.END);
        refreshed.SimNumber!.SimStatus.Should().Be(SimStatus.AVAILABLE);

        var failedResult = context.AuctionResults.Single(r => r.AuctionId == auction.Id);
        failedResult.AuctionResultStatus.Should().Be(AuctionResultStatus.FAILED);
        failedResult.CancelledReason.Should().Contain("tối thiểu 2");

        deposit.DepositStatus.Should().Be(DepositStatus.RELEASED);
        participant.Status.Should().Be(ParticipantStatus.REFUNDED);

        participantWallet.LockedBalance.Should().Be(0m);
        participantWallet.AvailableBalance.Should().Be(220_000_000m);
        participantWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);

        mockLedger.Verify(l => l.PostAuctionDepositReleaseAsync(
            participantWallet.Id,
            20_000_000m,
            deposit.Id,
            It.IsAny<CancellationToken>()), Times.Once);
        mockRedis.Verify(r => r.ActivateAuctionInCacheAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PlaceBidCommand_WhenScheduleWithRequireMinTwoAndOnlyOneParticipant_BlocksJitActivation()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var auction = SeedAuction(context, requireMinTwoParticipants: true, depositedParticipantCount: 1);
        var participant = auction.Participants.Single();

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.Auctions).Returns(new AuctionRepository(context));
        mockUow.Setup(u => u.Bids).Returns(new BidRepository(context));
        mockUow.Setup(u => u.Wallets).Returns(new WalletRepository(context));
        mockUow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(ct => context.SaveChangesAsync(ct));

        var mockRedis = new Mock<IRedisAuctionCacheService>();
        mockRedis.Setup(r => r.PlaceBidAtomicAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LuaBidResult(false, "ERR_AUCTION_CACHE_MISS", "Miss", Guid.NewGuid(), auction.Id, participant.Id, participant.UserAccountId, 101_000_000m, 0, 0, false, 0));

        var handler = new PlaceBidCommandHandler(
            mockUow.Object,
            mockRedis.Object,
            new Mock<IAuctionRealtimeNotifier>().Object,
            new Mock<IAuctionDelayQueueService>().Object,
            Options.Create(new AuctionDefaultSettings()));

        await Assert.ThrowsAsync<BadRequestException>(() =>
            handler.Handle(new PlaceBidCommand(101_000_000m, auction.Id, participant.UserAccountId), default));
        auction.AuctionStatus.Should().Be(AuctionStatus.SCHEDULE);
    }

    [Fact]
    public async Task AcceptDutchBuyCommand_WhenScheduleWithRequireMinTwoAndOnlyOneParticipant_BlocksJitActivation()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var auction = SeedAuction(context, requireMinTwoParticipants: true, depositedParticipantCount: 1, auctionType: AuctionType.DUTCH);
        var participant = auction.Participants.Single();

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.Auctions).Returns(new AuctionRepository(context));
        mockUow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(ct => context.SaveChangesAsync(ct));

        var mockScope = new Mock<IAuctionSettlementScope>();
        mockScope.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var mockScopeFactory = new Mock<IAuctionSettlementScopeFactory>();
        mockScopeFactory.Setup(f => f.BeginAsync(auction.Id, It.IsAny<CancellationToken>())).ReturnsAsync(mockScope.Object);

        var handler = new AcceptDutchBuyCommandHandler(
            mockUow.Object,
            mockScopeFactory.Object,
            new Mock<ILedgerService>().Object,
            new Mock<IAuctionRealtimeNotifier>().Object,
            new Mock<IAuctionDelayQueueService>().Object,
            new Mock<INotificationService>().Object,
            new Mock<IPdfContractService>().Object,
            Options.Create(new AuctionDefaultSettings()));

        await Assert.ThrowsAsync<BadRequestException>(() =>
            handler.Handle(new AcceptDutchBuyCommand(auction.Id, participant.UserAccountId), default));
        auction.AuctionStatus.Should().Be(AuctionStatus.SCHEDULE);
    }

    [Fact]
    public void CookieService_WhenCrossSiteHttpsViaForwardedProto_EmitsSameSiteNoneSecureHttpOnlyPartitioned()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Host = new HostString("elated-canary.ngrok-free.dev");
        httpContext.Request.Headers["X-Forwarded-Proto"] = "https";
        httpContext.Request.Headers.Origin = "http://localhost:3000";

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var env = new Mock<IHostEnvironment>();
        env.Setup(e => e.EnvironmentName).Returns(Environments.Development);

        var service = new CookieService(accessor, env.Object, Options.Create(new AuthCookieSettings()));
        service.SetAuthCookies("acc-token", DateTime.UtcNow.AddMinutes(30), "ref-token", DateTime.UtcNow.AddDays(7));

        var cookies = httpContext.Response.Headers.SetCookie.ToArray();
        cookies.Should().HaveCount(2);
        cookies.Should().AllSatisfy(header =>
        {
            header.Should().ContainEquivalentOf("samesite=none");
            header.Should().ContainEquivalentOf("secure");
            header.Should().ContainEquivalentOf("httponly");
            header.Should().ContainEquivalentOf("partitioned");
        });
        cookies.Should().Contain(h => h != null && h.Contains("refreshToken=ref-token") && h.Contains("path=/api/auth", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CookieService_WhenProductionSameSite_EmitsSameSiteStrictSecureWithoutPartitioned()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("trustsim.vn");
        httpContext.Request.Headers.Origin = "https://trustsim.vn";

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var env = new Mock<IHostEnvironment>();
        env.Setup(e => e.EnvironmentName).Returns(Environments.Production);

        var service = new CookieService(accessor, env.Object, Options.Create(new AuthCookieSettings()));
        service.SetAuthCookies("acc-token", DateTime.UtcNow.AddMinutes(30), "ref-token", DateTime.UtcNow.AddDays(7));

        var cookies = httpContext.Response.Headers.SetCookie.ToArray();
        cookies.Should().HaveCount(2);
        cookies.Should().AllSatisfy(header =>
        {
            header.Should().ContainEquivalentOf("samesite=strict");
            header.Should().ContainEquivalentOf("secure");
            header.Should().ContainEquivalentOf("httponly");
            header.Should().NotContainEquivalentOf("partitioned");
        });
    }

    [Fact]
    public void CookieService_WhenLocalHttpSameSite_EmitsSameSiteLaxNonSecure()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "http";
        httpContext.Request.Host = new HostString("localhost", 5142);
        httpContext.Request.Headers.Origin = "http://localhost:3000";

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var env = new Mock<IHostEnvironment>();
        env.Setup(e => e.EnvironmentName).Returns(Environments.Development);

        var service = new CookieService(accessor, env.Object, Options.Create(new AuthCookieSettings()));
        service.SetAuthCookies("acc-token", DateTime.UtcNow.AddMinutes(30), "ref-token", DateTime.UtcNow.AddDays(7));

        var cookies = httpContext.Response.Headers.SetCookie.ToArray();
        cookies.Should().HaveCount(2);
        cookies.Should().AllSatisfy(header =>
        {
            header.Should().ContainEquivalentOf("samesite=lax");
            header.Should().NotContainEquivalentOf("; secure");
            header.Should().ContainEquivalentOf("httponly");
            header.Should().NotContainEquivalentOf("partitioned");
        });
    }
}
