using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Commands;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Financial.Commands;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Application.Features.Financial.DTOs.Responses;
using TrustSimBackend.Application.Features.Financial.Queries;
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

/// <summary>
/// Unit tests verifying Plan 1 fixes (FIN-FIX-01..FIN-FIX-14):
/// AdminFinancialOverview 5010 balance, large-scale streaming audit, journal signature/balance checks,
/// auto-LOCKED isolation preserving auction FROZEN, PlaceBid/Deposit/SePay LOCKED guards,
/// AdminLockWallet/AdminFreezeWallet boundaries, and DbSeeder LOCKED persistence.
/// </summary>
public class FinancialBugsAndWalletLockTests
{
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
        services.AddScoped<ISimNumberRepository, SimNumberRepository>();
        services.AddScoped<IAuctionTransactionRepository, AuctionTransactionRepository>();
        services.AddScoped<IEscrowRepository, EscrowRepository>();
        var sp = services.BuildServiceProvider();
        return new UnitOfWork(context, sp);
    }

    private static (UserAccount User, Wallet Wallet) CreateUserAndWallet(
        decimal available = 0m,
        decimal locked = 0m,
        WalletStatus status = WalletStatus.ACTIVE,
        string? userName = null)
    {
        var userId = Guid.NewGuid();
        var user = new UserAccount
        {
            Id = userId,
            UserName = userName ?? $"user_{userId:N}",
            Email = $"{userId:N}@trustsim.vn",
            Role = UserRole.USER,
            IsActive = true,
            IsDeleted = false
        };
        var wallet = new Wallet
        {
            Id = Guid.NewGuid(),
            UserAccountId = userId,
            UserAccount = user,
            AvailableBalance = available,
            LockedBalance = locked,
            WalletStatus = status
        };
        return (user, wallet);
    }

    [Fact]
    public async Task FIN_FIX_01_AdminFinancialOverview_WithAdminAdjustment5010_ShouldRemainBalanced()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (user, wallet) = CreateUserAndWallet();
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var ledger = new DoubleEntryLedgerService(uow, signer, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));
        var verifier = new LedgerIntegrityVerifier(uow, signer, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings()));

        var adjustHandler = new AdminAdjustBalanceCommandHandler(uow, ledger);
        await adjustHandler.Handle(new AdminAdjustBalanceCommand(wallet.Id, 250_000m, "Bù lỗi đối soát", Guid.NewGuid()), CancellationToken.None);

        var overviewHandler = new GetAdminFinancialOverviewQueryHandler(uow, verifier, Options.Create(new QueryLimitSettings()));
        var overview = await overviewHandler.Handle(new GetAdminFinancialOverviewQuery(), CancellationToken.None);

        overview.TotalAdminAdjustment.Should().Be(250_000m);
        overview.Integrity.IsAccountingEquationBalanced.Should().BeTrue();
        overview.Integrity.IsChainValid.Should().BeTrue();
    }

    [Fact]
    public async Task FIN_FIX_02_FullAudit_WhenOver1000Wallets_ShouldNotTruncateAndShouldDetectLastUnbalancedWallet()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var wallets = new List<Wallet>(1050);
        for (int i = 0; i < 1050; i++)
        {
            wallets.Add(new Wallet
            {
                Id = Guid.NewGuid(),
                UserAccountId = Guid.NewGuid(),
                AvailableBalance = i == 1049 ? 500_000m : 0m,
                LockedBalance = 0m,
                WalletStatus = WalletStatus.ACTIVE
            });
        }
        await context.Wallets.AddRangeAsync(wallets);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var verifier = new LedgerIntegrityVerifier(uow, signer, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings()));

        var report = await verifier.GenerateFullAuditReportAsync(CancellationToken.None);

        report.IsBalanceReconciled.Should().BeFalse();
        report.Reconciliations.Should().ContainSingle(r => r.WalletId == wallets[1049].Id && r.Discrepancy == 500_000m);
        var updatedWallet = await context.Wallets.AsNoTracking().FirstAsync(w => w.Id == wallets[1049].Id);
        updatedWallet.WalletStatus.Should().Be(WalletStatus.LOCKED);
    }

    [Fact]
    public async Task FIN_FIX_03_FullAudit_ShouldVerifyJournalSignaturesAndDoubleEntryBalance()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (user, wallet) = CreateUserAndWallet();
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var ledger = new DoubleEntryLedgerService(uow, signer, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));
        var verifier = new LedgerIntegrityVerifier(uow, signer, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings()));

        var journal = await ledger.PostDepositAsync(wallet.Id, 1_000_000m, "DEP-JRN-01", "EXT-01");
        await uow.SaveChangesAsync();

        var cleanReport = await verifier.GenerateFullAuditReportAsync(CancellationToken.None);
        cleanReport.TotalJournalsScanned.Should().Be(1);
        cleanReport.HasFraudDetected.Should().BeFalse();

        // Corrupt journal signature directly via InMemory context (bypassing relational interceptor)
        var trackedJournal = await context.LedgerJournals.FirstAsync(j => j.Id == journal.Id);
        trackedJournal.SignedHash = "INVALID_SIG==";
        await context.SaveChangesAsync();

        var tamperedReport = await verifier.GenerateFullAuditReportAsync(CancellationToken.None);
        tamperedReport.IsSignatureValid.Should().BeFalse();
        tamperedReport.Anomalies.Should().Contain(a => a.AnomalyType == "JOURNAL_SIGNATURE_INVALID" && a.EntryId == journal.Id);
    }

    [Fact]
    public async Task FIN_FIX_04_And_05_UnbalancedWalletBecomesLockedWithPreLockStatus_AndAuctionRestoreDoesNotOverwriteLocked()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (user, wallet) = CreateUserAndWallet(status: WalletStatus.FROZEN);
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var ledger = new DoubleEntryLedgerService(uow, signer, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));
        var verifier = new LedgerIntegrityVerifier(uow, signer, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings()));

        await ledger.PostDepositAsync(wallet.Id, 1_000_000m, "DEP-04", "EXT-04");
        await uow.SaveChangesAsync();

        // Tamper snapshot balance while user is in FROZEN auction state
        wallet.AvailableBalance = 99_000_000m;
        await context.SaveChangesAsync();

        var report = await verifier.GenerateFullAuditReportAsync(CancellationToken.None);
        report.IsBalanceReconciled.Should().BeFalse();

        var lockedWallet = await context.Wallets.FirstAsync(w => w.Id == wallet.Id);
        lockedWallet.WalletStatus.Should().Be(WalletStatus.LOCKED);
        lockedWallet.PreLockWalletStatus.Should().Be(WalletStatus.FROZEN);
        lockedWallet.FrozenAt.Should().NotBeNull();
        lockedWallet.FrozenReason.Should().StartWith("[SYSTEM_AUDIT_LOCK]");

        // Simulate auction end calling RestoreFromAuctionFreeze(): must NOT unlock LOCKED!
        lockedWallet.RestoreFromAuctionFreeze();
        lockedWallet.WalletStatus.Should().Be(WalletStatus.LOCKED);
        lockedWallet.PreLockWalletStatus.Should().Be(WalletStatus.ACTIVE);
    }

    [Fact]
    public async Task FIN_FIX_07_PlaceBid_WhenWalletLocked_ShouldRejectWithFriendlyBadRequest()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (user, wallet) = CreateUserAndWallet(available: 100_000_000m, status: WalletStatus.LOCKED);
        wallet.FrozenReason = "[SYSTEM_AUDIT_LOCK] Lệch số dư.";
        var auctionId = Guid.NewGuid();
        var participant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = auctionId,
            UserAccountId = user.Id,
            UserAccount = user,
            Status = ParticipantStatus.DEPOSIT_PAID
        };
        var auction = new Domain.Entities.Auctions.Auction
        {
            Id = auctionId,
            AuctionCode = "AUC-LOCK-BID",
            AuctionStatus = AuctionStatus.ACTIVE,
            StartAt = DateTime.UtcNow.AddMinutes(-10),
            EndAt = DateTime.UtcNow.AddMinutes(30),
            AuthorId = Guid.NewGuid(),
            SimNumberId = Guid.NewGuid(),
            Participants = new List<AuctionParticipant> { participant }
        };
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.Auctions.AddAsync(auction);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var handler = new PlaceBidCommandHandler(
            uow,
            Mock.Of<IRedisAuctionCacheService>(),
            Mock.Of<IAuctionRealtimeNotifier>(),
            Mock.Of<IAuctionDelayQueueService>(),
            Options.Create(new AuctionDefaultSettings()));

        var act = () => handler.Handle(new PlaceBidCommand(150_000_000m, auctionId, user.Id), CancellationToken.None);
        var ex = await act.Should().ThrowAsync<BadRequestException>();
        ex.Which.Message.Should().Contain("toàn vẹn tài chính");
    }

    [Fact]
    public async Task FIN_FIX_08_And_09_DepositAndSepayWebhook_WhenWalletLocked_ShouldRejectWithFriendlyBadRequest()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (user, wallet) = CreateUserAndWallet(status: WalletStatus.LOCKED);
        wallet.FrozenReason = "[SYSTEM_AUDIT_LOCK] Phát hiện bất thường.";
        var pendingTx = new WalletTransaction
        {
            Id = Guid.NewGuid(),
            WalletId = wallet.Id,
            Wallet = wallet,
            TransactionCode = "TS999888",
            WalletTransactionType = WalletTransactionType.TOP_UP,
            TransactionStatus = TransactionStatus.PENDING,
            Amount = 500_000m
        };
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.WalletTransactions.AddAsync(pendingTx);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var sepayMock = new Mock<ISePayService>();
        sepayMock.Setup(s => s.ValidateWebhookToken(It.IsAny<string>())).Returns(true);
        sepayMock.Setup(s => s.ExtractTransactionCode(It.IsAny<string>())).Returns("TS999888");

        var depositHandler = new CreateDepositCommandHandler(uow, sepayMock.Object, Options.Create(new WalletLimitSettings()));
        var depositEx = await Assert.ThrowsAsync<BadRequestException>(() =>
            depositHandler.Handle(new CreateDepositCommand(500_000m, "nap", user.Id, null), CancellationToken.None));
        depositEx.Message.Should().Contain("toàn vẹn tài chính");
        sepayMock.Verify(s => s.GenerateTransactionCode(), Times.Never);

        var intentHandler = new CreateDepositIntentCommandHandler(uow, sepayMock.Object, Options.Create(new WalletLimitSettings()));
        var intentEx = await Assert.ThrowsAsync<BadRequestException>(() =>
            intentHandler.Handle(new CreateDepositIntentCommand(user.Id, 500_000m, null), CancellationToken.None));
        intentEx.Message.Should().Contain("toàn vẹn tài chính");

        var webhookHandler = new ProcessSepayWebhookCommandHandler(
            uow,
            sepayMock.Object,
            Mock.Of<ILedgerService>(),
            Mock.Of<IRedisAuctionCacheService>(),
            Mock.Of<INotificationService>(),
            NullLogger<ProcessSepayWebhookCommandHandler>.Instance);

        var webhookDto = new SepayWebhookDto
        {
            Id = 1234567,
            Gateway = "Vietcombank",
            TransferType = "in",
            TransferAmount = 500_000m,
            Content = "TS999888",
            Code = "TS999888"
        };
        var webhookEx = await Assert.ThrowsAsync<BadRequestException>(() =>
            webhookHandler.Handle(new ProcessSepayWebhookCommand(webhookDto, "Apikey test"), CancellationToken.None));
        webhookEx.Message.Should().Contain("toàn vẹn tài chính");
    }

    [Fact]
    public async Task FIN_FIX_10_11_12_13_AdminLockUnlockAndFreezeBoundary_ShouldEnforceReconciliationAndPreserveAuctionFreeze()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (user, wallet) = CreateUserAndWallet(status: WalletStatus.FROZEN);
        var auction = new Domain.Entities.Auctions.Auction
        {
            Id = Guid.NewGuid(),
            AuctionCode = "AUC-ACTIVE-LOCK",
            AuctionStatus = AuctionStatus.ACTIVE,
            StartAt = DateTime.UtcNow.AddMinutes(-5),
            EndAt = DateTime.UtcNow.AddMinutes(30),
            AuthorId = Guid.NewGuid(),
            SimNumberId = Guid.NewGuid()
        };
        var participant = new AuctionParticipant
        {
            Id = Guid.NewGuid(),
            AuctionId = auction.Id,
            Auction = auction,
            UserAccountId = user.Id,
            Status = ParticipantStatus.DEPOSIT_PAID
        };
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.Auctions.AddAsync(auction);
        await context.AuctionParticipants.AddAsync(participant);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var ledger = new DoubleEntryLedgerService(uow, signer, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));

        await ledger.PostDepositAsync(wallet.Id, 2_000_000m, "DEP-LOCK-1", "EXT-LOCK-1");
        await uow.SaveChangesAsync();

        var blacklistMock = new Mock<ITokenBlacklistService>();
        var lockHandler = new AdminLockWalletCommandHandler(uow, blacklistMock.Object);
        var freezeHandler = new AdminFreezeWalletCommandHandler(uow);

        // 1. Admin Lock wallet while user is FROZEN in active auction + disable user account
        var adminId = Guid.NewGuid();
        var locked = await lockHandler.Handle(new AdminLockWalletCommand(wallet.Id, true, "Nghi vấn gian lận đấu giá", true, adminId), CancellationToken.None);
        locked.Should().BeTrue();
        wallet.WalletStatus.Should().Be(WalletStatus.LOCKED);
        wallet.PreLockWalletStatus.Should().Be(WalletStatus.FROZEN);
        user.IsActive.Should().BeFalse();
        user.IsDeleted.Should().BeFalse();
        blacklistMock.Verify(b => b.RevokeAllUserTokensAsync(user.Id, It.IsAny<TimeSpan>()), Times.Once);

        // 2. Freeze endpoint MUST NOT unlock a LOCKED wallet
        await Assert.ThrowsAsync<BadRequestException>(() =>
            freezeHandler.Handle(new AdminFreezeWalletCommand(wallet.Id, false), CancellationToken.None));
        wallet.WalletStatus.Should().Be(WalletStatus.LOCKED);

        // 3. Unlock MUST reject if balance is out of sync with ledger
        wallet.AvailableBalance = 9_999_999m;
        await context.SaveChangesAsync();
        await Assert.ThrowsAsync<BadRequestException>(() =>
            lockHandler.Handle(new AdminLockWalletCommand(wallet.Id, false, "Mở khóa test lệch", false, adminId), CancellationToken.None));

        // 4. Restore balance & Unlock while auction is still ACTIVE -> restores to FROZEN (NOT ACTIVE!)
        wallet.AvailableBalance = 2_000_000m;
        await context.SaveChangesAsync();
        await lockHandler.Handle(new AdminLockWalletCommand(wallet.Id, false, "Đã đối soát xong", false, adminId), CancellationToken.None);
        wallet.WalletStatus.Should().Be(WalletStatus.FROZEN);

        // 5. Lock again, finish auction, and unlock -> now restores to ACTIVE
        await lockHandler.Handle(new AdminLockWalletCommand(wallet.Id, true, "Khóa lại kiểm tra", false, adminId), CancellationToken.None);
        auction.AuctionStatus = AuctionStatus.END;
        await context.SaveChangesAsync();
        wallet.RestoreFromAuctionFreeze(); // Simulates auction end worker updating PreLockWalletStatus -> ACTIVE
        await context.SaveChangesAsync();

        await lockHandler.Handle(new AdminLockWalletCommand(wallet.Id, false, "Hết đấu giá, mở khóa hoàn toàn", false, adminId), CancellationToken.None);
        wallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);
        wallet.PreLockWalletStatus.Should().BeNull();
    }

    [Fact]
    public async Task FIN_FIX_14_DbSeeder_ShouldSeedSuspiciousBotAsLockedAndPreserveLockedUserActiveFlagOnReseed()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        await DbSeeder.SeedAsync(context);

        var botUser = await context.UserAccounts.Include(u => u.Wallet).FirstAsync(u => u.UserName == "user_suspicious_bot");
        botUser.Wallet.Should().NotBeNull();
        botUser.Wallet!.WalletStatus.Should().Be(WalletStatus.LOCKED);
        botUser.Wallet.FrozenReason.Should().Contain("SEED_FRAUD_BOT");

        // Lock bidder_beta & disable account, then re-run SeedAsync -> must stay disabled & LOCKED
        var betaUser = await context.UserAccounts.Include(u => u.Wallet).FirstAsync(u => u.UserName == "bidder_beta");
        betaUser.IsActive = false;
        betaUser.Wallet!.Lock("Admin khóa kiểm tra restart", "ADMIN");
        await context.SaveChangesAsync();

        await DbSeeder.SeedAsync(context);

        var betaAfter = await context.UserAccounts.Include(u => u.Wallet).FirstAsync(u => u.UserName == "bidder_beta");
        betaAfter.IsActive.Should().BeFalse();
        betaAfter.Wallet!.WalletStatus.Should().Be(WalletStatus.LOCKED);

        // Verify clean ledger reconciliation on all seeded wallets
        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var verifier = new LedgerIntegrityVerifier(uow, signer, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings()));
        var report = await verifier.GenerateFullAuditReportAsync(CancellationToken.None);
        report.HasFraudDetected.Should().BeFalse();
    }
}
