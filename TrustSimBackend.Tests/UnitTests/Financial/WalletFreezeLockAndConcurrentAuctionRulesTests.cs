using System.IdentityModel.Tokens.Jwt;
using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Commands;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Factory;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Auction.Strategies;
using TrustSimBackend.Application.Features.Financial.Commands;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Application.Features.Financial.Queries;
using TrustSimBackend.Application.Features.Trade.Commands;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Extensions;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Services.Financial;
using TrustSimBackend.Infrastructure.Workers.Auction;
using TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;
using TrustSimBackend.Tests.Common;
using Xunit;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Tests.UnitTests.Financial;

/// <summary>
/// Kiểm thử hồi quy toàn diện cho Kế hoạch chuẩn hóa FROZEN/LOCKED, SecurityStamp và Mô hình 1 Phiên Mua - Tự do Bán nhiều SIM.
/// </summary>
public class WalletFreezeLockAndConcurrentAuctionRulesTests
{
    private sealed class NoOpSettlementScope : IAuctionSettlementScope
    {
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpSettlementScopeFactory : IAuctionSettlementScopeFactory
    {
        public Task<IAuctionSettlementScope> BeginAsync(Guid auctionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IAuctionSettlementScope>(new NoOpSettlementScope());
    }

    private static IUnitOfWork BuildUnitOfWork(TestTrustSimDbContext context)
    {
        var services = new ServiceCollection();
        services.AddScoped<TrustSimDbContext>(_ => context);
        services.AddScoped<IUserAccountRepository, UserAccountRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IWalletRepository, WalletRepository>();
        services.AddScoped<IWalletTransactionRepository, WalletTransactionRepository>();
        services.AddScoped<ILedgerJournalRepository, LedgerJournalRepository>();
        services.AddScoped<ILedgerEntryRepository, LedgerEntryRepository>();
        services.AddScoped<IPaymentIntentRepository, PaymentIntentRepository>();
        services.AddScoped<IAuctionRepository, AuctionRepository>();
        services.AddScoped<IBidRepository, BidRepository>();
        services.AddScoped<ITradeTransactionRepository, TradeTransactionRepository>();
        services.AddScoped<ITransferProofReviewRepository, TransferProofReviewRepository>();
        services.AddScoped<ISimNumberRepository, SimNumberRepository>();
        services.AddScoped<ISimOwnershipRepository, SimOwnershipRepository>();
        services.AddScoped<ISimVerificationRepository, SimVerificationRepository>();
        services.AddScoped<IAuctionTransactionRepository, AuctionTransactionRepository>();
        services.AddScoped<IEscrowRepository, EscrowRepository>();
        return new UnitOfWork(context, services.BuildServiceProvider());
    }

    private static (ILedgerService Ledger, ISellerListingDepositService SellerDeposits) BuildLedgerServices(IUnitOfWork uow)
    {
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var auctionDefaults = Options.Create(new AuctionDefaultSettings());
        var ledger = new DoubleEntryLedgerService(uow, signer, NullLogger<DoubleEntryLedgerService>.Instance, auctionDefaults);
        var sellerDeposits = new SellerListingDepositService(uow, ledger, auctionDefaults, NullLogger<SellerListingDepositService>.Instance);
        return (ledger, sellerDeposits);
    }

    private static (UserAccount User, Wallet Wallet) CreateUserAndWallet(string userName, decimal available = 0m, decimal locked = 0m)
    {
        var userId = Guid.NewGuid();
        var user = new UserAccount
        {
            Id = userId,
            UserName = userName,
            Email = $"{userName}@trustsim.vn",
            Role = UserRole.USER,
            IsActive = true,
            IsDeleted = false,
            SecurityStamp = Guid.NewGuid().ToString("N")
        };
        var wallet = new Wallet
        {
            Id = Guid.NewGuid(),
            UserAccountId = userId,
            UserAccount = user,
            AvailableBalance = available,
            LockedBalance = locked,
            WalletStatus = WalletStatus.ACTIVE
        };
        user.Wallet = wallet;
        return (user, wallet);
    }

    private static async Task<SimNumber> SeedVerifiedSimAsync(TestTrustSimDbContext context, Guid ownerId, string phone)
    {
        var carrier = await context.SimCarriers.FirstOrDefaultAsync();
        if (carrier == null)
        {
            carrier = new SimCarrier
            {
                Id = Guid.NewGuid(),
                CarrierName = "Viettel",
                IsActive = true
            };
            await context.SimCarriers.AddAsync(carrier);
        }

        var prefix = await context.PhonePrefixes.FirstOrDefaultAsync();
        if (prefix == null)
        {
            prefix = new PhonePrefix
            {
                Id = Guid.NewGuid(),
                PrefixValue = "098",
                SimCarrierId = carrier.Id,
                SimCarrier = carrier,
                IsActive = true
            };
            await context.PhonePrefixes.AddAsync(prefix);
        }

        var sim = new SimNumber
        {
            Id = Guid.NewGuid(),
            PhoneNumber = phone,
            PhonePrefixId = prefix.Id,
            PhonePrefix = prefix,
            SimStatus = SimStatus.AVAILABLE,
            CreatedDate = DateTime.UtcNow,
            IsActive = true
        };
        var ownership = new SimOwnership
        {
            Id = Guid.NewGuid(),
            SimNumberId = sim.Id,
            UserAccountId = ownerId,
            OwnershipStatus = OwnershipStatus.ACTIVE,
            AcquistionType = AcquistionType.INITIAL_VERIFICATION
        };
        var verification = new SimVerification
        {
            Id = Guid.NewGuid(),
            SimOwnershipId = ownership.Id,
            VerificationStatus = VerificationStatus.VERIFIED,
            VerificationMethod = "TEST",
            RequestedAt = DateTime.UtcNow,
            VerifiedAt = DateTime.UtcNow
        };
        await context.SimNumbers.AddAsync(sim);
        await context.SimOwnerships.AddAsync(ownership);
        await context.SimVerifications.AddAsync(verification);
        return sim;
    }

    [Fact]
    public async Task Phase1_AdminLockWallet_UnlockReEnablesAccount_ClearsRevocation_AndJwtCarriesSecurityStamp()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (user, wallet) = CreateUserAndWallet("seller_vip_test", available: 0m);
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var blacklist = new TokenBlacklistService(memoryCache, NullLogger<TokenBlacklistService>.Instance);

        var jwtGenerator = new JwtTokenGenerator(Options.Create(new JwtSettings
        {
            SecretKey = "SuperSecretKeyForTrustSimTestingOnly_1234567890!",
            Issuer = "TrustSim",
            Audience = "TrustSimClient",
            AccessTokenExpiryMinutes = 30,
            RefreshTokenExpiryDays = 7
        }));

        var oldStamp = user.SecurityStamp;
        var oldTokenResult = jwtGenerator.GenerateTokens(user, null);
        var oldJwt = new JwtSecurityTokenHandler().ReadJwtToken(oldTokenResult.AccessToken);
        oldJwt.Claims.First(c => c.Type == "security_stamp").Value.Should().Be(oldStamp);

        var lockHandler = new AdminLockWalletCommandHandler(uow, blacklist);
        var adminId = Guid.NewGuid();

        // 1. Lock wallet + user account
        await lockHandler.Handle(new AdminLockWalletCommand(wallet.Id, true, "Kiểm toán bất thường", true, adminId), CancellationToken.None);

        user.IsActive.Should().BeFalse();
        user.IsDeleted.Should().BeFalse();
        user.SecurityStamp.Should().NotBe(oldStamp);
        wallet.WalletStatus.Should().Be(WalletStatus.LOCKED);
        (await blacklist.IsUserRevokedAsync(user.Id, oldJwt.ValidFrom)).Should().BeTrue();

        // 2. Unlock wallet (AlsoUnlockUserAccount defaults to true) -> re-enables user & clears revocation cache
        await lockHandler.Handle(new AdminLockWalletCommand(wallet.Id, false, "Đã kiểm toán xong", false, adminId), CancellationToken.None);

        wallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);
        user.IsActive.Should().BeTrue();
        user.IsDeleted.Should().BeFalse();

        var newTokenResult = jwtGenerator.GenerateTokens(user, null);
        var newJwt = new JwtSecurityTokenHandler().ReadJwtToken(newTokenResult.AccessToken);

        // New token works immediately even within the same second, while old token's security_stamp mismatches
        (await blacklist.IsUserRevokedAsync(user.Id, newJwt.ValidFrom)).Should().BeFalse();
        newJwt.Claims.First(c => c.Type == "security_stamp").Value.Should().Be(user.SecurityStamp);
        oldJwt.Claims.First(c => c.Type == "security_stamp").Value.Should().NotBe(user.SecurityStamp);
    }

    [Fact]
    public async Task Phase2_AdminFreezeWallet_PreservedAcrossRestore_AndRespectsActiveBuyingObligation()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (buyer, buyerWallet) = CreateUserAndWallet("buyer_admin_freeze", available: 5_000_000m);
        var (seller, sellerWallet) = CreateUserAndWallet("seller_admin_freeze", available: 5_000_000m);
        await context.UserAccounts.AddRangeAsync(buyer, seller);
        await context.Wallets.AddRangeAsync(buyerWallet, sellerWallet);

        var activeAuction = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-AF-01",
            AuthorId = seller.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.ACTIVE,
            StartingPrice = 1_000_000m,
            CurrentPrice = 1_000_000m,
            StartAt = DateTime.UtcNow.AddMinutes(-5),
            EndAt = DateTime.UtcNow.AddMinutes(10),
            RegistrationStartAt = DateTime.UtcNow.AddHours(-1),
            RegistrationEndAt = DateTime.UtcNow.AddMinutes(-5)
        };
        var participant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = activeAuction.Id,
            UserAccountId = buyer.Id,
            Status = ParticipantStatus.DEPOSIT_PAID,
            JoinedAt = DateTime.UtcNow.AddMinutes(-10)
        };
        await context.Auctions.AddAsync(activeAuction);
        await context.AuctionParticipants.AddAsync(participant);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var freezeHandler = new AdminFreezeWalletCommandHandler(uow);

        // Admin manual freeze adds [ADMIN_FREEZE]
        await freezeHandler.Handle(new AdminFreezeWalletCommand(buyerWallet.Id, Freeze: true), CancellationToken.None);
        buyerWallet.WalletStatus.Should().Be(WalletStatus.FROZEN);
        buyerWallet.IsAdminFrozen.Should().BeTrue();

        // Auction RestoreFromAuctionFreeze MUST NOT overwrite [ADMIN_FREEZE]
        buyerWallet.RestoreFromAuctionFreeze();
        buyerWallet.WalletStatus.Should().Be(WalletStatus.FROZEN);
        buyerWallet.IsAdminFrozen.Should().BeTrue();

        // Admin unfreeze while active buying obligation exists -> strips [ADMIN_FREEZE] but keeps auction FROZEN
        await freezeHandler.Handle(new AdminFreezeWalletCommand(buyerWallet.Id, Freeze: false), CancellationToken.None);
        buyerWallet.WalletStatus.Should().Be(WalletStatus.FROZEN);
        buyerWallet.IsAdminFrozen.Should().BeFalse();

        // Once auction ends, Admin unfreeze (or RestoreFromAuctionFreeze) restores ACTIVE
        activeAuction.AuctionStatus = AuctionStatus.END;
        await context.SaveChangesAsync();
        buyerWallet.RestoreFromAuctionFreeze();
        buyerWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);
    }

    [Fact]
    public async Task Phase2_BuyerToBuyer_BlockedFromScheduleToPendingPayment_AndUnlockedAtPendingSignature()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (seller, sellerWallet) = CreateUserAndWallet("seller_b2b", available: 10_000_000m);
        var (buyer, buyerWallet) = CreateUserAndWallet("buyer_b2b", available: 10_000_000m);
        await context.UserAccounts.AddRangeAsync(seller, buyer);
        await context.Wallets.AddRangeAsync(sellerWallet, buyerWallet);

        var sim1 = await SeedVerifiedSimAsync(context, seller.Id, "0988000001");
        var sim2 = await SeedVerifiedSimAsync(context, seller.Id, "0988000002");
        var buyerOwnSim = await SeedVerifiedSimAsync(context, buyer.Id, "0988000003");

        var now = DateTime.UtcNow;
        var auctionA = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-B2B-A",
            AuthorId = seller.Id,
            SimNumberId = sim1.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.SCHEDULE,
            StartingPrice = 1_000_000m,
            CurrentPrice = 1_000_000m,
            StartAt = now.AddMinutes(30),
            EndAt = now.AddMinutes(60),
            RegistrationStartAt = now.AddMinutes(-10),
            RegistrationEndAt = now.AddMinutes(25),
            AuctionRule = new AuctionRule { Id = Guid.NewGuid(), DepositAmount = 0m }
        };
        var auctionB = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-B2B-B",
            AuthorId = seller.Id,
            SimNumberId = sim2.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.SCHEDULE,
            StartingPrice = 1_000_000m,
            CurrentPrice = 1_000_000m,
            StartAt = now.AddHours(2),
            EndAt = now.AddHours(3),
            RegistrationStartAt = now.AddMinutes(-10),
            RegistrationEndAt = now.AddHours(1),
            AuctionRule = new AuctionRule { Id = Guid.NewGuid(), DepositAmount = 0m }
        };
        await context.Auctions.AddRangeAsync(auctionA, auctionB);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var (ledger, _) = BuildLedgerServices(uow);
        // Fund buyer wallet via ledger so balance matches
        await ledger.PostDepositAsync(buyerWallet.Id, 5_000_000m, "DEP-SEED-B2B", "Seed", cancellationToken: CancellationToken.None);
        await context.SaveChangesAsync();

        var redisMock = new Mock<IRedisAuctionCacheService>();
        var registerHandler = new RegisterParticipantCommandHandler(uow, ledger, redisMock.Object);

        // 1. Register in Auction A (deposit = 0) succeeds
        (await registerHandler.Handle(new RegisterParticipantCommand(auctionA.Id, buyer.Id), CancellationToken.None)).Should().BeTrue();

        // 2. Register in non-overlapping Auction B while A is SCHEDULE (deposit = 0) -> MUST BE BLOCKED (Mua-Mua)
        await FluentActions.Invoking(() => registerHandler.Handle(new RegisterParticipantCommand(auctionB.Id, buyer.Id), CancellationToken.None))
            .Should().ThrowAsync<BadRequestException>();

        // 3. Auction A goes ACTIVE & PENDING_PAYMENT -> buyer wallet is FROZEN -> blocks both RegisterParticipant & CreateAuction (Mua-Bán)
        auctionA.AuctionStatus = AuctionStatus.END;
        var participantA = await context.AuctionParticipants.SingleAsync(p => p.AuctionId == auctionA.Id && p.UserAccountId == buyer.Id);
        participantA.Status = ParticipantStatus.WON;
        buyerWallet.WalletStatus = WalletStatus.FROZEN;
        buyerWallet.FrozenReason = "Đang chờ thanh toán phiên thắng.";

        var resultA = new AuctionResult
        {
            Id = Guid.NewGuid(),
            AuctionId = auctionA.Id,
            WinnerId = participantA.Id,
            InitialWinnerId = participantA.Id,
            InitialWinningPrice = 1_500_000m,
            FinalPrice = 1_500_000m,
            AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT,
            PaymentDeadline = now.AddHours(24),
            DeterminedAt = now,
            ConfirmedAt = now
        };
        await context.AuctionResults.AddAsync(resultA);
        await context.SaveChangesAsync();

        var createAuctionHandler = new CreateAuctionCommandHandler(
            uow,
            new AuctionFactory(new IAuctionStrategy[] { new EnglishAuctionStrategy(Options.Create(new AuctionDefaultSettings())), new DutchAuctionStrategy(Options.Create(new AuctionDefaultSettings())) }),
            Mock.Of<IAuctionRealtimeNotifier>(),
            Mock.Of<IAuctionDelayQueueService>(),
            ledger,
            Options.Create(new SellerDepositSettings { DepositRate = 0.05m, MinDepositAmount = 200_000m, MaxDepositAmount = 10_000_000m }),
            redisCache: redisMock.Object);

        var createCmd = new CreateAuctionCommand(
            SimNumberId: buyerOwnSim.Id,
            AuctionType: AuctionType.ENGLISH,
            StartingPrice: 2_000_000m,
            ReservePrice: 2_000_000m,
            StartAt: now.AddHours(5),
            EndAt: now.AddHours(6),
            RegistrationStartAt: now.AddMinutes(-5),
            RegistrationEndAt: now.AddHours(4),
            MinimumBidIncrement: 100_000m,
            DepositAmount: 200_000m,
            AuthorId: buyer.Id);

        // Mua-Bán blocked while FROZEN in PENDING_PAYMENT
        await FluentActions.Invoking(() => createAuctionHandler.Handle(createCmd, CancellationToken.None))
            .Should().ThrowAsync<BadRequestException>();

        // 4. Buyer pays remaining amount -> enters PendingSignature -> wallet returns to ACTIVE!
        var confirmPayHandler = new ConfirmWinnerPaymentCommandHandler(
            uow,
            new NoOpSettlementScopeFactory(),
            ledger,
            Mock.Of<IAuctionRealtimeNotifier>(),
            Mock.Of<IAuctionDelayQueueService>(),
            Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(),
            Options.Create(new AuctionDefaultSettings()),
            redisMock.Object);

        var paidDto = await confirmPayHandler.Handle(new ConfirmWinnerPaymentCommand(auctionA.Id, buyer.Id), CancellationToken.None);
        paidDto.AuctionResultStatus.Should().Be(AuctionResultStatus.CONFIRMED);
        buyerWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);

        // 5. Now at PendingSignature, Buyer CAN register for Auction B AND create a selling auction!
        (await registerHandler.Handle(new RegisterParticipantCommand(auctionB.Id, buyer.Id), CancellationToken.None)).Should().BeTrue();
        var createdDto = await createAuctionHandler.Handle(createCmd, CancellationToken.None);
        createdDto.AuthorId.Should().Be(buyer.Id);
    }

    [Fact]
    public async Task Phase2_SellerMultiSim_AndStrictConfirmTransfer_ReleasesSellerDepositWithoutBreakingBuyerFreeze()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (seller, sellerWallet) = CreateUserAndWallet("seller_multi", available: 0m);
        var (otherSeller, otherSellerWallet) = CreateUserAndWallet("other_seller", available: 0m);
        var (buyerOfS1, buyerOfS1Wallet) = CreateUserAndWallet("buyer_s1", available: 0m);
        await context.UserAccounts.AddRangeAsync(seller, otherSeller, buyerOfS1);
        await context.Wallets.AddRangeAsync(sellerWallet, otherSellerWallet, buyerOfS1Wallet);

        var sim1 = await SeedVerifiedSimAsync(context, seller.Id, "0988111111");
        var sim2 = await SeedVerifiedSimAsync(context, seller.Id, "0988222222");
        var simOther = await SeedVerifiedSimAsync(context, otherSeller.Id, "0988333333");
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var (ledger, sellerDepositService) = BuildLedgerServices(uow);
        await ledger.PostDepositAsync(sellerWallet.Id, 10_000_000m, "SEED-SELLER-MULTI", "Seed", cancellationToken: CancellationToken.None);
        await ledger.PostDepositAsync(buyerOfS1Wallet.Id, 10_000_000m, "SEED-BUYER-S1", "Seed", cancellationToken: CancellationToken.None);
        await context.SaveChangesAsync();

        var redisMock = new Mock<IRedisAuctionCacheService>();
        var now = DateTime.UtcNow;
        var createHandler = new CreateAuctionCommandHandler(
            uow,
            new AuctionFactory(new IAuctionStrategy[] { new EnglishAuctionStrategy(Options.Create(new AuctionDefaultSettings())), new DutchAuctionStrategy(Options.Create(new AuctionDefaultSettings())) }),
            Mock.Of<IAuctionRealtimeNotifier>(),
            Mock.Of<IAuctionDelayQueueService>(),
            ledger,
            Options.Create(new SellerDepositSettings { DepositRate = 0.05m, MinDepositAmount = 200_000m, MaxDepositAmount = 10_000_000m }),
            redisCache: redisMock.Object);

        // 1. Bán–Bán: Seller creates S1 (deposit 200k) and S2 (deposit 200k) simultaneously; wallet stays ACTIVE
        var aucS1Dto = await createHandler.Handle(new CreateAuctionCommand(
            SimNumberId: sim1.Id,
            AuctionType: AuctionType.ENGLISH,
            StartingPrice: 4_000_000m,
            ReservePrice: 4_000_000m,
            StartAt: now.AddHours(1),
            EndAt: now.AddHours(2),
            RegistrationStartAt: now.AddMinutes(-5),
            RegistrationEndAt: now.AddMinutes(55),
            MinimumBidIncrement: 100_000m,
            DepositAmount: 200_000m,
            AuthorId: seller.Id), CancellationToken.None);

        var aucS2Dto = await createHandler.Handle(new CreateAuctionCommand(
            SimNumberId: sim2.Id,
            AuctionType: AuctionType.ENGLISH,
            StartingPrice: 4_000_000m,
            ReservePrice: 4_000_000m,
            StartAt: now.AddHours(1),
            EndAt: now.AddHours(2),
            RegistrationStartAt: now.AddMinutes(-5),
            RegistrationEndAt: now.AddMinutes(55),
            MinimumBidIncrement: 100_000m,
            DepositAmount: 200_000m,
            AuthorId: seller.Id), CancellationToken.None);

        sellerWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);
        sellerWallet.LockedBalance.Should().Be(400_000m);
        sellerWallet.AvailableBalance.Should().Be(9_600_000m);

        // 2. Bán–Mua: Seller registers as Buyer in another auction (simOther) and that buying auction becomes ACTIVE -> Seller wallet becomes FROZEN
        var buyingAuction = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-OTHER-BUY",
            AuthorId = otherSeller.Id,
            SimNumberId = simOther.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.SCHEDULE,
            StartingPrice = 2_000_000m,
            CurrentPrice = 2_000_000m,
            StartAt = now.AddMinutes(10),
            EndAt = now.AddMinutes(40),
            RegistrationStartAt = now.AddMinutes(-10),
            RegistrationEndAt = now.AddMinutes(5),
            AuctionRule = new AuctionRule { Id = Guid.NewGuid(), DepositAmount = 300_000m }
        };
        await context.Auctions.AddAsync(buyingAuction);
        await context.SaveChangesAsync();

        var registerHandler = new RegisterParticipantCommandHandler(uow, ledger, redisMock.Object);
        (await registerHandler.Handle(new RegisterParticipantCommand(buyingAuction.Id, seller.Id), CancellationToken.None)).Should().BeTrue();

        buyingAuction.AuctionStatus = AuctionStatus.ACTIVE;
        sellerWallet.WalletStatus = WalletStatus.FROZEN;
        sellerWallet.FrozenReason = "Đang tham gia phiên mua AUC-OTHER-BUY.";
        await context.SaveChangesAsync();

        // 3. S1 finishes and Buyer confirms receipt in STRICT mode -> MUST release S1 seller deposit (200k), keep S2 (200k) + BuyingAuction (300k) locked, AND keep Seller FROZEN for buyingAuction!
        var escrowId = Guid.NewGuid();
        var trade = new TradeTransaction
        {
            Id = Guid.NewGuid(),
            TradeTransactionCode = "TRD-S1-STRICT",
            TradeTransactionStatus = TradeTransactionStatus.PendingTransfer,
            AuctionId = aucS1Dto.Id,
            BuyerId = buyerOfS1.Id,
            SellerId = seller.Id,
            SimNumberId = sim1.Id,
            IsActive = true
        };
        var escrow = new Escrow
        {
            Id = escrowId,
            TradeTransactionId = trade.Id,
            EscrowAmount = 4_000_000m,
            EscrowStatus = EscrowStatus.HELD,
            HeldAt = now
        };
        trade.Escrow = escrow;
        trade.TransferContract = new TransferContract
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = trade.Id,
            ContractStatus = ContractStatus.FULLY_SIGNED,
            DocumentUrl = "https://example.com/contract.pdf",
            DocumentHash = "hash"
        };
        trade.SimTransfer = new SimTransfer
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = trade.Id,
            SimTransferStatus = SimTransferStatus.PENDING_BUYER_ACTION
        };
        var approvedSellerProof = new TransferProof
        {
            Id = Guid.NewGuid(),
            SimTransferId = trade.SimTransfer.Id,
            AuctionId = aucS1Dto.Id,
            SubmittedByUserId = seller.Id,
            ProofType = TransferProofType.SELLER_HANDOVER,
            ProofStatus = ProofStatus.APPROVED,
            VerifiedAt = now
        };
        await ledger.PostEscrowHoldAsync(buyerOfS1Wallet.Id, 4_000_000m, 0m, escrowId, CancellationToken.None);
        await context.TradeTransactions.AddAsync(trade);
        await context.TransferProofs.AddAsync(approvedSellerProof);
        await context.SaveChangesAsync();

        var confirmHandler = new ConfirmSimTransferCommandHandler(
            uow,
            ledger,
            Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(),
            Mock.Of<IPdfSigningService>(),
            Mock.Of<ICloudStorageService>(),
            Mock.Of<IAuctionDelayQueueService>(),
            NullLogger<ConfirmSimTransferCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings { DefaultFeePercent = 0.05m }),
            Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true }),
            sellerDepositService: sellerDepositService,
            redisCache: redisMock.Object);

        await confirmHandler.Handle(new ConfirmSimTransferCommand(trade.Id, buyerOfS1.Id), CancellationToken.None);

        var reloadedSellerWallet = await context.Wallets.AsNoTracking().SingleAsync(w => w.UserAccountId == seller.Id);
        // S1 deposit (200k) released; S2 (200k) + buyingAuction (300k) = 500k still locked
        reloadedSellerWallet.LockedBalance.Should().Be(500_000m);
        // Seller still actively buying in buyingAuction -> wallet MUST remain FROZEN!
        reloadedSellerWallet.WalletStatus.Should().Be(WalletStatus.FROZEN);
        // Net payout (3,800,000) + released S1 deposit (200,000) = +4,000,000 on top of 9,300,000 = 13,300,000
        reloadedSellerWallet.AvailableBalance.Should().Be(13_300_000m);
        redisMock.Verify(x => x.SyncWalletBalanceAsync(seller.Id, 13_300_000m, 500_000m, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Phase2_RunnerUp_BusyCannotBeOffered_FreeReLocksDeposit_AndForfeitDoesNotLoop()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (seller, sellerWallet) = CreateUserAndWallet("seller_ru", available: 0m);
        var (winner, winnerWallet) = CreateUserAndWallet("winner_ru", available: 0m);
        var (runnerUp, runnerUpWallet) = CreateUserAndWallet("runnerup_ru", available: 0m);
        var (otherSeller, otherSellerWallet) = CreateUserAndWallet("other_seller_ru", available: 0m);
        await context.UserAccounts.AddRangeAsync(seller, winner, runnerUp, otherSeller);
        await context.Wallets.AddRangeAsync(sellerWallet, winnerWallet, runnerUpWallet, otherSellerWallet);

        var sim = await SeedVerifiedSimAsync(context, seller.Id, "0988444444");
        var otherSim = await SeedVerifiedSimAsync(context, otherSeller.Id, "0988555555");
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var (ledger, sellerDepositService) = BuildLedgerServices(uow);
        await ledger.PostDepositAsync(sellerWallet.Id, 5_000_000m, "SEED-RU-S", "Seed", cancellationToken: CancellationToken.None);
        await ledger.PostDepositAsync(winnerWallet.Id, 5_000_000m, "SEED-RU-W", "Seed", cancellationToken: CancellationToken.None);
        await ledger.PostDepositAsync(runnerUpWallet.Id, 5_000_000m, "SEED-RU-R", "Seed", cancellationToken: CancellationToken.None);
        await context.SaveChangesAsync();

        var now = DateTime.UtcNow;
        var auction = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-RU-01",
            AuthorId = seller.Id,
            SimNumberId = sim.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.END,
            StartingPrice = 1_000_000m,
            CurrentPrice = 2_000_000m,
            StartAt = now.AddHours(-2),
            EndAt = now.AddHours(-1),
            RegistrationStartAt = now.AddHours(-3),
            RegistrationEndAt = now.AddHours(-2),
            AuctionRule = new AuctionRule
            {
                Id = Guid.NewGuid(),
                DepositAmount = 200_000m,
                SellerDepositAmount = 200_000m,
                RequireSellerApprovalForRunnerUp = true,
                MinimumUniqueBiddersForRunnerUp = 2,
                MaxPriceGapRatioForRunnerUp = 2.0m
            }
        };
        await ledger.PostSellerListingDepositLockAsync(sellerWallet.Id, 200_000m, auction.Id, CancellationToken.None);

        var winnerP = new AuctionParticipant { Id = Guid.NewGuid(), AuctionId = auction.Id, UserAccountId = winner.Id, Status = ParticipantStatus.WON, JoinedAt = now.AddHours(-3) };
        var winnerDepId = Guid.NewGuid();
        await ledger.PostAuctionDepositLockAsync(winnerWallet.Id, 200_000m, winnerDepId, CancellationToken.None);
        winnerWallet.WalletStatus = WalletStatus.FROZEN;
        winnerP.Deposits.Add(new AuctionDeposit { Id = winnerDepId, ParticipantId = winnerP.Id, DepositCode = "DEP-W1", DepositAmount = 200_000m, DepositStatus = DepositStatus.LOCKED });

        var runnerUpP = new AuctionParticipant { Id = Guid.NewGuid(), AuctionId = auction.Id, UserAccountId = runnerUp.Id, Status = ParticipantStatus.RUNNER_UP, JoinedAt = now.AddHours(-3) };
        // Runner-Up's initial deposit was already RELEASED at auction end
        runnerUpP.Deposits.Add(new AuctionDeposit { Id = Guid.NewGuid(), ParticipantId = runnerUpP.Id, DepositCode = "DEP-RU-OLD", DepositAmount = 200_000m, DepositStatus = DepositStatus.RELEASED });

        var result = new AuctionResult
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            WinnerId = winnerP.Id,
            InitialWinnerId = winnerP.Id,
            InitialWinningPrice = 2_000_000m,
            FinalPrice = 2_000_000m,
            RunnerUpParticipantId = runnerUpP.Id,
            RunnerUpFinalPrice = 1_800_000m,
            WinType = AuctionWinType.NONE,
            AuctionResultStatus = AuctionResultStatus.PENDING_PAYMENT,
            PaymentDeadline = now.AddHours(24),
            DeterminedAt = now,
            ConfirmedAt = now
        };
        await context.Auctions.AddAsync(auction);
        await context.AuctionParticipants.AddRangeAsync(winnerP, runnerUpP);
        await context.Bids.AddRangeAsync(
            new Bid { Id = Guid.NewGuid(), AuctionId = auction.Id, ParticipantId = runnerUpP.Id, BidAmount = 1_800_000m, Status = BidStatus.OUTBIB, PlacedAt = now.AddHours(-1.5) },
            new Bid { Id = Guid.NewGuid(), AuctionId = auction.Id, ParticipantId = winnerP.Id, BidAmount = 2_000_000m, Status = BidStatus.WINNING, PlacedAt = now.AddHours(-1.2) });
        await context.AuctionResults.AddAsync(result);
        await context.SaveChangesAsync();

        var forfeitHandler = new ForfeitWinnerPurchaseCommandHandler(
            uow, ledger, Mock.Of<INotificationService>(), Mock.Of<IAuctionRealtimeNotifier>(),
            Mock.Of<IAuctionDelayQueueService>(), Options.Create(new AuctionDefaultSettings()), sellerDepositService);

        // 1. Winner forfeits while Runner-Up is FREE -> moves to PENDING_SELLER_CONFIRMATION, Winner wallet restored to ACTIVE
        var forfeitRes1 = await forfeitHandler.Handle(new ForfeitWinnerPurchaseCommand(auction.Id, winner.Id, "Không mua nữa"), CancellationToken.None);
        forfeitRes1.AuctionResultStatus.Should().Be(AuctionResultStatus.PENDING_SELLER_CONFIRMATION);
        winnerWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);

        // 2. Seller approves Runner-Up while Runner-Up is FREE -> RUNNER_UP_PENDING
        var approveHandler = new SellerApproveRunnerUpCommandHandler(
            uow, ledger, Mock.Of<INotificationService>(), Mock.Of<IAuctionRealtimeNotifier>(),
            Mock.Of<IAuctionDelayQueueService>(), sellerDepositService);
        var approveRes = await approveHandler.Handle(new SellerApproveRunnerUpCommand(auction.Id, seller.Id, IsApproved: true, null), CancellationToken.None);
        approveRes.AuctionResultStatus.Should().Be(AuctionResultStatus.RUNNER_UP_PENDING);

        // 3. Runner-Up accepts offer -> re-locks 200k deposit delta & freezes Runner-Up wallet for PENDING_PAYMENT!
        var acceptRuHandler = new AcceptRunnerUpOfferCommandHandler(
            uow, Mock.Of<IAuctionRealtimeNotifier>(), Mock.Of<IAuctionDelayQueueService>(), Mock.Of<INotificationService>(),
            new NoOpSettlementScopeFactory(), ledger);
        var acceptRes = await acceptRuHandler.Handle(new AcceptRunnerUpOfferCommand(auction.Id, runnerUp.Id), CancellationToken.None);
        acceptRes.AuctionResultStatus.Should().Be(AuctionResultStatus.PENDING_PAYMENT);
        acceptRes.WinType.Should().Be(AuctionWinType.RUNNER_UP_TAKEOVER);
        runnerUpWallet.WalletStatus.Should().Be(WalletStatus.FROZEN);
        runnerUpWallet.LockedBalance.Should().Be(200_000m);
        runnerUpWallet.AvailableBalance.Should().Be(4_800_000m);

        // 4. Runner-Up then forfeits too -> MUST NOT self-re-offer loop; transitions to FAILED, restores Runner-Up wallet to ACTIVE, releases Seller deposit!
        var forfeitRes2 = await forfeitHandler.Handle(new ForfeitWinnerPurchaseCommand(auction.Id, runnerUp.Id, "Á quân đổi ý"), CancellationToken.None);
        forfeitRes2.AuctionResultStatus.Should().Be(AuctionResultStatus.FAILED);
        runnerUpWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);
        runnerUpWallet.LockedBalance.Should().Be(0m);
        sellerWallet.LockedBalance.Should().Be(0m);
        sim.SimStatus.Should().Be(SimStatus.AVAILABLE);

        // 5. Verify busy Runner-Up check when Seller tries to approve
        var busyAuction = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-BUSY-CHECK",
            AuthorId = otherSeller.Id,
            SimNumberId = otherSim.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.SCHEDULE,
            StartingPrice = 1_000_000m,
            CurrentPrice = 1_000_000m,
            StartAt = now.AddHours(1),
            EndAt = now.AddHours(2),
            RegistrationStartAt = now.AddMinutes(-10),
            RegistrationEndAt = now.AddMinutes(50)
        };
        await context.Auctions.AddAsync(busyAuction);
        await context.AuctionParticipants.AddAsync(new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = busyAuction.Id,
            UserAccountId = runnerUp.Id,
            Status = ParticipantStatus.REGISTERED,
            JoinedAt = now
        });
        result.AuctionResultStatus = AuctionResultStatus.PENDING_SELLER_CONFIRMATION;
        await context.SaveChangesAsync();

        var busyApproveRes = await approveHandler.Handle(new SellerApproveRunnerUpCommand(auction.Id, seller.Id, IsApproved: true, null), CancellationToken.None);
        busyApproveRes.AuctionResultStatus.Should().Be(AuctionResultStatus.FAILED);
    }

    [Fact]
    public async Task Phase2_AdminCancelAuction_BlockedWhenTradeExists_AndUpdateTradeStatus_BlockedWhenEscrowHeld()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (seller, sellerWallet) = CreateUserAndWallet("seller_guard", available: 5_000_000m);
        var (buyer, buyerWallet) = CreateUserAndWallet("buyer_guard", available: 5_000_000m);
        await context.UserAccounts.AddRangeAsync(seller, buyer);
        await context.Wallets.AddRangeAsync(sellerWallet, buyerWallet);

        var sim = await SeedVerifiedSimAsync(context, seller.Id, "0988666666");
        var auction = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-GUARD-01",
            AuthorId = seller.Id,
            SimNumberId = sim.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.END,
            StartingPrice = 1_000_000m,
            CurrentPrice = 1_000_000m,
            StartAt = DateTime.UtcNow.AddHours(-2),
            EndAt = DateTime.UtcNow.AddHours(-1),
            RegistrationStartAt = DateTime.UtcNow.AddHours(-3),
            RegistrationEndAt = DateTime.UtcNow.AddHours(-2)
        };
        var trade = new TradeTransaction
        {
            Id = Guid.NewGuid(),
            TradeTransactionCode = "TRD-GUARD-01",
            TradeTransactionStatus = TradeTransactionStatus.PendingSignature,
            AuctionId = auction.Id,
            BuyerId = buyer.Id,
            SellerId = seller.Id,
            SimNumberId = sim.Id,
            IsActive = true
        };
        trade.Escrow = new Escrow
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = trade.Id,
            EscrowAmount = 1_000_000m,
            EscrowStatus = EscrowStatus.HELD,
            HeldAt = DateTime.UtcNow
        };
        await context.Auctions.AddAsync(auction);
        await context.TradeTransactions.AddAsync(trade);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var (ledger, sellerDepositService) = BuildLedgerServices(uow);

        var cancelAuctionHandler = new AdminCancelAuctionCommandHandler(
            uow, ledger, Mock.Of<IAuctionRealtimeNotifier>(), Mock.Of<IAuctionDelayQueueService>(),
            Mock.Of<INotificationService>(), sellerDepositService: sellerDepositService);

        await FluentActions.Invoking(() => cancelAuctionHandler.Handle(new AdminCancelAuctionCommand(auction.Id, "Test cancel", Guid.NewGuid()), CancellationToken.None))
            .Should().ThrowAsync<BadRequestException>();

        var updateTradeHandler = new UpdateTradeStatusCommandHandler(uow, Mock.Of<INotificationService>());
        await FluentActions.Invoking(() => updateTradeHandler.Handle(new UpdateTradeStatusCommand(trade.Id, TradeTransactionStatus.Cancelled_ByAdmin), CancellationToken.None))
            .Should().ThrowAsync<BadRequestException>();
    }

    [Fact]
    public async Task Phase2_AdminGetWallets_DistinguishesAuctionFreeze_AndAuctionEndPreservesAdminFreeze_FRZ02()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (seller, sellerWallet) = CreateUserAndWallet("seller_frz02", available: 5_000_000m);
        var (winner, winnerWallet) = CreateUserAndWallet("winner_frz02", available: 0m);
        var (loser, loserWallet) = CreateUserAndWallet("loser_frz02", available: 0m);
        await context.UserAccounts.AddRangeAsync(seller, winner, loser);
        await context.Wallets.AddRangeAsync(sellerWallet, winnerWallet, loserWallet);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var (ledger, _) = BuildLedgerServices(uow);
        await ledger.PostDepositAsync(winnerWallet.Id, 2_000_000m, "DEP-FRZ02-W", "EXT-FRZ02-W");
        await ledger.PostDepositAsync(loserWallet.Id, 2_000_000m, "DEP-FRZ02-L", "EXT-FRZ02-L");
        await uow.SaveChangesAsync();

        var sim = await SeedVerifiedSimAsync(context, seller.Id, "0988777777");
        var now = DateTime.UtcNow;
        var auction = new AuctionEntity
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-FRZ02-01",
            AuthorId = seller.Id,
            SimNumberId = sim.Id,
            AuctionType = AuctionType.ENGLISH,
            AuctionStatus = AuctionStatus.ACTIVE,
            StartingPrice = 100_000m,
            CurrentPrice = 300_000m,
            StartAt = now.AddMinutes(-10),
            EndAt = now.AddMinutes(-1),
            RegistrationStartAt = now.AddHours(-1),
            RegistrationEndAt = now.AddMinutes(-10)
        };
        auction.AuctionRule = new AuctionRule
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            DepositAmount = 200_000m,
            MinimumBidIncrement = 50_000m,
            SellerDepositAmount = 0m
        };

        var winDepId = Guid.NewGuid();
        var loseDepId = Guid.NewGuid();
        var winParticipant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            UserAccountId = winner.Id,
            Status = ParticipantStatus.DEPOSIT_PAID,
            JoinedAt = now.AddMinutes(-20)
        };
        var loseParticipant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            UserAccountId = loser.Id,
            Status = ParticipantStatus.DEPOSIT_PAID,
            JoinedAt = now.AddMinutes(-20)
        };
        winParticipant.Deposits.Add(new AuctionDeposit
        {
            Id = winDepId,
            ParticipantId = winParticipant.Id,
            DepositCode = "DEP-WIN-FRZ02",
            DepositAmount = 200_000m,
            DepositStatus = DepositStatus.LOCKED
        });
        loseParticipant.Deposits.Add(new AuctionDeposit
        {
            Id = loseDepId,
            ParticipantId = loseParticipant.Id,
            DepositCode = "DEP-LOSE-FRZ02",
            DepositAmount = 200_000m,
            DepositStatus = DepositStatus.LOCKED
        });

        await ledger.PostAuctionDepositLockAsync(winnerWallet.Id, 200_000m, winDepId);
        await ledger.PostAuctionDepositLockAsync(loserWallet.Id, 200_000m, loseDepId);

        auction.Participants.Add(winParticipant);
        auction.Participants.Add(loseParticipant);
        auction.Bids.Add(new Bid
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            ParticipantId = winParticipant.Id,
            BidAmount = 300_000m,
            Status = BidStatus.ACCEPTED,
            PlacedAt = now.AddMinutes(-5)
        });
        auction.Bids.Add(new Bid
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            ParticipantId = loseParticipant.Id,
            BidAmount = 200_000m,
            Status = BidStatus.OUTBIB,
            PlacedAt = now.AddMinutes(-6)
        });
        await context.Auctions.AddAsync(auction);

        // Simulate auction start having frozen both participants operationally
        winnerWallet.WalletStatus = WalletStatus.FROZEN;
        winnerWallet.FrozenAt = now.AddMinutes(-10);
        winnerWallet.FrozenReason = $"Đang tham gia phiên đấu giá {auction.AuctionCode}.";
        loserWallet.WalletStatus = WalletStatus.FROZEN;
        loserWallet.FrozenAt = now.AddMinutes(-10);
        loserWallet.FrozenReason = $"Đang tham gia phiên đấu giá {auction.AuctionCode}.";
        await context.SaveChangesAsync();

        // 1. AdminGetWallets exposes IsAdminFrozen=false + FrozenReason before manual freeze
        var getWalletsHandler = new AdminGetWalletsQueryHandler(uow);
        var beforePage = await getWalletsHandler.Handle(new AdminGetWalletsQuery(new AdminWalletQueryFilter { Keyword = "frz02", PageSize = 10 }), CancellationToken.None);
        beforePage.Items.Should().HaveCount(3);
        var winnerDtoBefore = beforePage.Items.Single(x => x.Id == winnerWallet.Id);
        winnerDtoBefore.WalletStatus.Should().Be(WalletStatus.FROZEN);
        winnerDtoBefore.IsAdminFrozen.Should().BeFalse();
        winnerDtoBefore.FrozenReason.Should().Contain(auction.AuctionCode);

        // 2. Calling unfreeze (Freeze: false) when wallet is only operationally frozen must be rejected and preserve FrozenReason
        var freezeHandler = new AdminFreezeWalletCommandHandler(uow);
        await FluentActions.Invoking(() => freezeHandler.Handle(new AdminFreezeWalletCommand(winnerWallet.Id, Freeze: false), CancellationToken.None))
            .Should().ThrowAsync<BadRequestException>();
        winnerWallet.FrozenReason.Should().Contain(auction.AuctionCode);

        // 3. Admin applies [ADMIN_FREEZE] on both winner and loser while S1 is ACTIVE -> IsAdminFrozen=true
        await freezeHandler.Handle(new AdminFreezeWalletCommand(winnerWallet.Id, Freeze: true), CancellationToken.None);
        await freezeHandler.Handle(new AdminFreezeWalletCommand(loserWallet.Id, Freeze: true), CancellationToken.None);

        var duringPage = await getWalletsHandler.Handle(new AdminGetWalletsQuery(new AdminWalletQueryFilter { Keyword = "frz02", PageSize = 10 }), CancellationToken.None);
        var winnerDtoDuring = duringPage.Items.Single(x => x.Id == winnerWallet.Id);
        winnerDtoDuring.IsAdminFrozen.Should().BeTrue();
        winnerDtoDuring.FrozenReason.Should().StartWith(Wallet.AdminFreezePrefix);

        // 4. S1 ends via AuctionEndJobHandler (refunding loser + settling winner to PendingSignature) -> [ADMIN_FREEZE] MUST remain intact on BOTH!
        var emptyScopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var depositHelper = new SellerListingDepositHelper(
            NullLogger<SellerListingDepositHelper>.Instance,
            Options.Create(new AuctionDefaultSettings()));
        var endJobHandler = new AuctionEndJobHandler(
            context,
            Mock.Of<IAuctionRealtimeNotifier>(),
            ledger,
            Mock.Of<IAuctionDelayQueueService>(),
            depositHelper,
            emptyScopeFactory,
            NullLogger<AuctionEndJobHandler>.Instance,
            Options.Create(new AuctionDefaultSettings()));

        await endJobHandler.HandleAsync(new AuctionDelayJob
        {
            AuctionId = auction.Id,
            JobType = AuctionDelayJobTypes.AUCTION_END,
            ExecuteAt = now
        }, CancellationToken.None);

        winnerWallet.WalletStatus.Should().Be(WalletStatus.FROZEN);
        winnerWallet.IsAdminFrozen.Should().BeTrue();
        winnerWallet.FrozenReason.Should().StartWith(Wallet.AdminFreezePrefix);

        loserWallet.WalletStatus.Should().Be(WalletStatus.FROZEN);
        loserWallet.IsAdminFrozen.Should().BeTrue();
        loserWallet.FrozenReason.Should().StartWith(Wallet.AdminFreezePrefix);
    }

    [Fact]
    public async Task Statement_DateRange_UnspecifiedKind_IncludesWholeToDateDay_AndExcludesOutOfRange()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (buyer, buyerWallet) = CreateUserAndWallet("buyer_statement_dates", available: 500_000m);
        await context.UserAccounts.AddAsync(buyer);
        await context.Wallets.AddAsync(buyerWallet);

        var auctionId = Guid.NewGuid();
        var inDayAfternoon = new DateTime(2026, 12, 16, 14, 30, 0, DateTimeKind.Utc);
        var beforeMonthEnd = new DateTime(2026, 11, 30, 23, 59, 0, DateTimeKind.Utc);

        await context.WalletTransactions.AddRangeAsync(
            new WalletTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = buyerWallet.Id,
                TransactionCode = "WTX-IN-01",
                WalletTransactionType = WalletTransactionType.TOP_UP,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = 100_000m,
                BalanceBefore = 400_000m,
                BalanceAfter = 500_000m,
                CreatedAt = inDayAfternoon,
                CompletedAt = inDayAfternoon
            },
            new WalletTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = buyerWallet.Id,
                TransactionCode = "WTX-OUT-01",
                WalletTransactionType = WalletTransactionType.TOP_UP,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = 50_000m,
                BalanceBefore = 350_000m,
                BalanceAfter = 400_000m,
                CreatedAt = beforeMonthEnd,
                CompletedAt = beforeMonthEnd
            });

        await context.AuctionTransactions.AddRangeAsync(
            new AuctionTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = buyerWallet.Id,
                AuctionId = auctionId,
                AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = 20_000m,
                BalanceBefore = 500_000m,
                BalanceAfter = 480_000m,
                JournalCode = "JRN-IN-01",
                CreatedAt = inDayAfternoon,
                CompletedAt = inDayAfternoon
            },
            new AuctionTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = buyerWallet.Id,
                AuctionId = auctionId,
                AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = 20_000m,
                BalanceBefore = 350_000m,
                BalanceAfter = 370_000m,
                JournalCode = "JRN-OUT-01",
                CreatedAt = beforeMonthEnd,
                CompletedAt = beforeMonthEnd
            });

        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var handler = new GetUnifiedWalletStatementQueryHandler(uow);

        // Mobile passes YYYY-MM-DD which ASP.NET binds with DateTimeKind.Unspecified
        var filter = new UnifiedStatementQueryFilter
        {
            PageIndex = 1,
            PageSize = 20,
            FromDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified),
            ToDate = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Unspecified),
            SortBy = WalletTransactionSortBy.CreatedAt,
            SortOrder = SortOrder.Desc
        };

        var result = await handler.Handle(new GetUnifiedWalletStatementQuery(buyer.Id, filter), CancellationToken.None);

        result.Items.Should().HaveCount(2);
        result.Items.Select(x => x.ReferenceCode).Should().BeEquivalentTo(["WTX-IN-01", "JRN-IN-01"]);

        // Also check repository expressions produce ConstantExpression with DateTimeKind.Utc (required by Npgsql)
        var unspecifiedFrom = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var unspecifiedTo = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Unspecified);
        var appliedQuery = context.AuctionTransactions.ApplyDateRange(t => t.CreatedAt, unspecifiedFrom, unspecifiedTo);
        var exprString = appliedQuery.Expression.ToString();
        exprString.Should().Contain("Where");
        var whereLambda = (MethodCallExpression)appliedQuery.Expression;
        var innerWhere = (MethodCallExpression)whereLambda.Arguments[0];
        var toConstant = (ConstantExpression)((BinaryExpression)((LambdaExpression)((UnaryExpression)whereLambda.Arguments[1]).Operand).Body).Right;
        var fromConstant = (ConstantExpression)((BinaryExpression)((LambdaExpression)((UnaryExpression)innerWhere.Arguments[1]).Operand).Body).Right;
        ((DateTime)fromConstant.Value!).Kind.Should().Be(DateTimeKind.Utc);
        ((DateTime)toConstant.Value!).Kind.Should().Be(DateTimeKind.Utc);

        var filteredList = await uow.WalletTransactions.GetListByWalletIdAsync(buyerWallet.Id, unspecifiedFrom, unspecifiedTo);
        filteredList.Should().ContainSingle(x => x.TransactionCode == "WTX-IN-01");
    }
}
