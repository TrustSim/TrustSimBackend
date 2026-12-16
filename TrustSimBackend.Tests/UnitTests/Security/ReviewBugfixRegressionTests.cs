using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using TrustSimBackend.API.Controllers;
using TrustSimBackend.API.Middlewares;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Ai.Commands;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Queries;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Auction.Validators;
using TrustSimBackend.Application.Features.Financial.Commands;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Application.Features.Financial.DTOs.Responses;
using TrustSimBackend.Application.Features.Identity.Commands;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Sim.Commands;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Application.Features.System.Commands;
using TrustSimBackend.Application.Features.System.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.Commands;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Ai;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Services.Ai;
using TrustSimBackend.Infrastructure.Services.Financial;
using TrustSimBackend.Tests.Common;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Security;

public class ReviewBugfixRegressionTests
{
    private sealed class FakeClock(DateTime utcNow) : ISystemClock
    {
        public DateTime UtcNow { get; set; } = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
    }

    private sealed class InMemoryAtomicSnapshotStore : ISmartCaSessionStore
    {
        private readonly ConcurrentDictionary<Guid, SmartCaContractPdfSnapshot> _snapshots = new();

        public Task SaveAsync(SmartCaPendingContractSession session, TimeSpan ttl, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<SmartCaPendingContractSession?> GetAsync(string tranCodeOrTransactionId, CancellationToken cancellationToken = default)
            => Task.FromResult<SmartCaPendingContractSession?>(null);

        public Task<SmartCaPendingContractSession?> GetLatestForUserAsync(Guid tradeId, Guid userId, CancellationToken cancellationToken = default)
            => Task.FromResult<SmartCaPendingContractSession?>(null);

        public Task RemoveAsync(SmartCaPendingContractSession session, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SaveContractSnapshotAsync(SmartCaContractPdfSnapshot snapshot, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            _snapshots[snapshot.TradeId] = snapshot;
            return Task.CompletedTask;
        }

        public Task<SmartCaContractPdfSnapshot> GetOrCreateContractSnapshotAsync(
            SmartCaContractPdfSnapshot candidateSnapshot,
            TimeSpan ttl,
            CancellationToken cancellationToken = default)
        {
            var winner = _snapshots.GetOrAdd(candidateSnapshot.TradeId, candidateSnapshot);
            return Task.FromResult(winner);
        }

        public Task<SmartCaContractPdfSnapshot?> GetContractSnapshotAsync(Guid tradeId, CancellationToken cancellationToken = default)
        {
            _snapshots.TryGetValue(tradeId, out var snap);
            return Task.FromResult<SmartCaContractPdfSnapshot?>(snap);
        }
    }

    public sealed class FakeRemovedPlaceholder { }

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
        services.AddScoped<ITradeTransactionRepository, TradeTransactionRepository>();
        services.AddScoped<ITransferProofReviewRepository, TransferProofReviewRepository>();
        services.AddScoped<ISimCarrierRepository, SimCarrierRepository>();
        services.AddScoped<ISimCategoryRepository, SimCategoryRepository>();
        services.AddScoped<ISimCategoryMappingRepository, SimCategoryMappingRepository>();
        services.AddScoped<IPhonePrefixRepository, PhonePrefixRepository>();
        services.AddScoped<IFormatRhythmRepository, FormatRhythmRepository>();
        services.AddScoped<ISimNumberRepository, SimNumberRepository>();
        services.AddScoped<ISimRepository, SimRepository>();
        services.AddScoped<ISimOwnershipRepository, SimOwnershipRepository>();
        services.AddScoped<ISimVerificationRepository, SimVerificationRepository>();
        services.AddScoped<IAuctionRepository, AuctionRepository>();
        services.AddScoped<ISimValuationRepository, SimValuationRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IDocumentRepository, DocumentRepository>();
        services.AddScoped<IIdentityVerificationRepository, IdentityVerificationRepository>();
        var sp = services.BuildServiceProvider();
        return new UnitOfWork(context, sp);
    }

    private static IFormFile CreateFormFile(byte[] bytes, string fileName, string contentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
    {
        var stream = new MemoryStream(bytes);
        return new FormFile(stream, 0, bytes.Length, "File", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
    }

    /* ─── B01: Webhook SePay Fail-Closed ───────────────────────────────────────── */

    [Fact]
    public async Task B01_WebhookMissingOrWrongSecret_MustRejectAndKeepWalletUnchanged()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var userId = Guid.NewGuid();
        var wallet = new Wallet
        {
            Id = Guid.NewGuid(),
            UserAccountId = userId,
            AvailableBalance = 0m,
            LockedBalance = 0m,
            WalletStatus = WalletStatus.ACTIVE
        };
        var tx = new WalletTransaction
        {
            Id = Guid.NewGuid(),
            WalletId = wallet.Id,
            TransactionCode = "TS2612060001",
            Amount = 130_000m,
            WalletTransactionType = WalletTransactionType.TOP_UP,
            TransactionStatus = TransactionStatus.PENDING
        };
        await context.Wallets.AddAsync(wallet);
        await context.WalletTransactions.AddAsync(tx);
        await context.SaveChangesAsync();

        var configuredSePay = new SePayService(
            Options.Create(new SePaySettings { WebhookToken = "real-secret-key", ApiKey = "real-api-key" }),
            NullLogger<SePayService>.Instance);

        configuredSePay.ValidateWebhookToken(null).Should().BeFalse();
        configuredSePay.ValidateWebhookToken("   ").Should().BeFalse();
        configuredSePay.ValidateWebhookToken("Apikey wrong-secret").Should().BeFalse();
        configuredSePay.ValidateWebhookToken("Apikey real-secret-key").Should().BeTrue();
        configuredSePay.ValidateWebhookToken("Bearer real-secret-key").Should().BeTrue();

        var unconfiguredSePay = new SePayService(
            Options.Create(new SePaySettings { WebhookToken = "", ApiKey = "YOUR_SEPAY_KEY" }),
            NullLogger<SePayService>.Instance);
        unconfiguredSePay.ValidateWebhookToken(null).Should().BeFalse();
        unconfiguredSePay.ValidateWebhookToken("Apikey YOUR_SEPAY_KEY").Should().BeFalse();

        var uow = BuildUnitOfWork(context);
        var ledger = new DoubleEntryLedgerService(
            uow,
            new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance),
            NullLogger<DoubleEntryLedgerService>.Instance,
            Options.Create(new AuctionDefaultSettings()));
        var handler = new ProcessSepayWebhookCommandHandler(
            uow,
            configuredSePay,
            ledger,
            Mock.Of<IRedisAuctionCacheService>(),
            Mock.Of<INotificationService>(),
            NullLogger<ProcessSepayWebhookCommandHandler>.Instance);

        var payload = new SepayWebhookDto
        {
            Id = 90001,
            Gateway = "MBBank",
            TransferType = "in",
            TransferAmount = 130_000m,
            Content = "TS2612060001",
            Code = "TS2612060001"
        };

        await Assert.ThrowsAsync<UnauthorizedException>(() =>
            handler.Handle(new ProcessSepayWebhookCommand(payload, null), CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedException>(() =>
            handler.Handle(new ProcessSepayWebhookCommand(payload, "Apikey bad"), CancellationToken.None));

        var persistedWallet = await context.Wallets.AsNoTracking().SingleAsync(w => w.Id == wallet.Id);
        persistedWallet.AvailableBalance.Should().Be(0m);
        (await context.LedgerJournals.CountAsync()).Should().Be(0);
    }

    /* ─── B14: Concurrent Duplicate Webhook Exactly-Once ───────────────────────── */

    [Fact]
    public async Task B14_ConcurrentDuplicateWebhook_ShouldCreditExactlyOnceAndReturnTrue()
    {
        var dbName = $"b14-webhook-{Guid.NewGuid():N}";
        var walletId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var txCode = "TS2612069999";

        using (var seedCtx = TestTrustSimDbContext.CreateInMemory(dbName))
        {
            await seedCtx.UserAccounts.AddAsync(new UserAccount
            {
                Id = userId,
                UserName = "user_b14",
                Email = "user_b14@test.vn",
                Role = UserRole.USER,
                IsActive = true
            });
            await seedCtx.Wallets.AddAsync(new Wallet
            {
                Id = walletId,
                UserAccountId = userId,
                AvailableBalance = 0m,
                LockedBalance = 0m,
                WalletStatus = WalletStatus.ACTIVE
            });
            await seedCtx.WalletTransactions.AddAsync(new WalletTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = walletId,
                TransactionCode = txCode,
                Amount = 250_000m,
                WalletTransactionType = WalletTransactionType.TOP_UP,
                TransactionStatus = TransactionStatus.PENDING
            });
            await seedCtx.SaveChangesAsync();
        }

        var sePayService = new SePayService(
            Options.Create(new SePaySettings { WebhookToken = "webhook-secret" }),
            NullLogger<SePayService>.Instance);
        var signing = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var payload = new SepayWebhookDto
        {
            Id = 777888,
            Gateway = "MBBank",
            TransferType = "in",
            TransferAmount = 250_000m,
            Content = txCode,
            Code = txCode
        };

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 5).Select(async _ =>
        {
            using var ctx = TestTrustSimDbContext.CreateInMemory(dbName);
            var uow = BuildUnitOfWork(ctx);
            var ledger = new DoubleEntryLedgerService(uow, signing, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));
            var handler = new ProcessSepayWebhookCommandHandler(
                uow,
                sePayService,
                ledger,
                Mock.Of<IRedisAuctionCacheService>(),
                Mock.Of<INotificationService>(),
                NullLogger<ProcessSepayWebhookCommandHandler>.Instance);

            await barrier.Task;
            return await handler.Handle(new ProcessSepayWebhookCommand(payload, "Apikey webhook-secret"), CancellationToken.None);
        }).ToArray();

        barrier.SetResult();
        var results = await Task.WhenAll(tasks);

        results.Should().OnlyContain(r => r);

        using var verifyCtx = TestTrustSimDbContext.CreateInMemory(dbName);
        var wallet = await verifyCtx.Wallets.AsNoTracking().SingleAsync(w => w.Id == walletId);
        wallet.AvailableBalance.Should().Be(250_000m);
        (await verifyCtx.LedgerJournals.CountAsync(j => j.IdempotencyKey == "SEPAY-777888")).Should().Be(1);
    }

    /* ─── B06 & B07: Disabled/Locked User & DB Role Sync in Middleware ─────────── */

    [Fact]
    public async Task B06_And_B07_UserContextMiddleware_ShouldRejectLockedOrDisabledUserAndEnforceLiveDbRole()
    {
        var dbName = $"b06-b07-auth-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var secret = "super-secret-jwt-key-for-regression-test-2026!";

        using (var seedCtx = TestTrustSimDbContext.CreateInMemory(dbName))
        {
            await seedCtx.UserAccounts.AddAsync(new UserAccount
            {
                Id = userId,
                UserName = "admin_test",
                Email = "admin_test@trustsim.vn",
                Role = UserRole.ADMIN,
                IsActive = true,
                IsDeleted = false,
                SecurityStamp = "stamp-1"
            });
            await seedCtx.SaveChangesAsync();
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:SecretKey"] = secret,
            ["JwtSettings:Issuer"] = "TrustSimTest",
            ["JwtSettings:Audience"] = "TrustSimTest"
        });
        builder.Services.Configure<JwtSettings>(builder.Configuration.GetSection(JwtSettings.SectionName));
        builder.Services.AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()));
        builder.Services.AddSingleton<ITokenBlacklistService, TokenBlacklistService>();
        builder.Services.AddScoped<TrustSimDbContext>(_ => TestTrustSimDbContext.CreateInMemory(dbName));
        builder.Services.AddScoped<IUserAccountRepository, UserAccountRepository>();
        builder.Services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        builder.Services.AddScoped<IUnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<TrustSimDbContext>(), sp));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
                    ValidateIssuer = true,
                    ValidIssuer = "TrustSimTest",
                    ValidateAudience = true,
                    ValidAudience = "TrustSimTest",
                    ValidateLifetime = true,
                    RoleClaimType = ClaimTypes.Role
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(TestAuthProbeController).Assembly);

        await using var app = builder.Build();
        app.UseMiddleware<GlobalExceptionMiddleware>();
        app.UseRouting();
        app.UseAuthentication();
        app.UseMiddleware<UserContextMiddleware>();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        try
        {
            var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                "TrustSimTest",
                "TrustSimTest",
                [
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                    new Claim(ClaimTypes.Role, "ADMIN")
                ],
                DateTime.UtcNow.AddMinutes(-1),
                DateTime.UtcNow.AddMinutes(30),
                new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256)));

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // Initially active ADMIN -> 200
            (await client.GetAsync("/api/test-auth-probe/admin")).StatusCode.Should().Be(HttpStatusCode.OK);

            // B07: Demote persisted role in DB to USER -> old ADMIN token must get 403 on admin route
            using (var roleCtx = TestTrustSimDbContext.CreateInMemory(dbName))
            {
                var dbUser = await roleCtx.UserAccounts.SingleAsync(u => u.Id == userId);
                dbUser.Role = UserRole.USER;
                await roleCtx.SaveChangesAsync();
            }

            (await client.GetAsync("/api/test-auth-probe/admin")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.GetAsync("/api/test-auth-probe/me")).StatusCode.Should().Be(HttpStatusCode.OK);

            // B06a: Direct DB IsActive = false -> existing token rejected immediately with 401
            using (var disableCtx = TestTrustSimDbContext.CreateInMemory(dbName))
            {
                var dbUser = await disableCtx.UserAccounts.SingleAsync(u => u.Id == userId);
                dbUser.IsActive = false;
                await disableCtx.SaveChangesAsync();
            }

            (await client.GetAsync("/api/test-auth-probe/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // Re-enable, then lock via AdminToggleUserStatusCommandHandler -> both IsActive=false & IsDeleted=true & 401
            using (var toggleCtx = TestTrustSimDbContext.CreateInMemory(dbName))
            {
                var dbUser = await toggleCtx.UserAccounts.IgnoreQueryFilters().SingleAsync(u => u.Id == userId);
                dbUser.IsActive = true;
                dbUser.IsDeleted = false;
                await toggleCtx.SaveChangesAsync();

                var toggleHandler = new AdminToggleUserStatusCommandHandler(
                    BuildUnitOfWork(toggleCtx),
                    app.Services.GetRequiredService<ITokenBlacklistService>());
                await toggleHandler.Handle(new AdminToggleUserStatusCommand(userId, IsActive: false), CancellationToken.None);
            }

            (await client.GetAsync("/api/test-auth-probe/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            using var verifyCtx = TestTrustSimDbContext.CreateInMemory(dbName);
            var lockedUser = await verifyCtx.UserAccounts.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == userId);
            lockedUser.IsActive.Should().BeFalse();
            lockedUser.IsDeleted.Should().BeFalse();

            // Re-enable via AdminToggleUserStatusCommandHandler -> must succeed without NotFoundException and restore IsActive=true
            using (var enableCtx = TestTrustSimDbContext.CreateInMemory(dbName))
            {
                var enableHandler = new AdminToggleUserStatusCommandHandler(
                    BuildUnitOfWork(enableCtx),
                    app.Services.GetRequiredService<ITokenBlacklistService>());
                var enabled = await enableHandler.Handle(new AdminToggleUserStatusCommand(userId, IsActive: true), CancellationToken.None);
                enabled.Should().BeTrue();
            }

            using var verifyEnabledCtx = TestTrustSimDbContext.CreateInMemory(dbName);
            var unlockedUser = await verifyEnabledCtx.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
            unlockedUser.IsActive.Should().BeTrue();
            unlockedUser.IsDeleted.Should().BeFalse();
        }
        finally
        {
            await app.StopAsync();
        }
    }

    /* ─── B09: Conflict of Interest on TransferProof Claim / Reassign / Review ── */

    [Fact]
    public async Task B09_StaffPartyToTrade_CannotClaimApproveOrBeReassignedProof()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var buyerId = Guid.NewGuid();
        var consultantSellerId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var independentStaffId = Guid.NewGuid();
        var auctionId = Guid.NewGuid();
        var tradeId = Guid.NewGuid();
        var proofId = Guid.NewGuid();

        await context.UserAccounts.AddRangeAsync(
            new UserAccount { Id = buyerId, UserName = "buyer", Email = "buyer@test.vn", Role = UserRole.USER, IsActive = true },
            new UserAccount { Id = consultantSellerId, UserName = "consultant_seller", Email = "seller@test.vn", Role = UserRole.CONSULTANT, IsActive = true },
            new UserAccount { Id = adminId, UserName = "admin", Email = "admin@test.vn", Role = UserRole.ADMIN, IsActive = true },
            new UserAccount { Id = independentStaffId, UserName = "staff_indep", Email = "indep@test.vn", Role = UserRole.CONSULTANT, IsActive = true });

        var carrierId = Guid.NewGuid();
        var prefixId = Guid.NewGuid();
        var simId = Guid.NewGuid();
        await context.SimCarriers.AddAsync(new SimCarrier { Id = carrierId, CarrierCode = "VT", CarrierName = "Viettel" });
        await context.PhonePrefixes.AddAsync(new PhonePrefix { Id = prefixId, PrefixValue = "098", SimCarrierId = carrierId });
        await context.SimNumbers.AddAsync(new SimNumber { Id = simId, PhoneNumber = "0980000009", PhonePrefixId = prefixId, SimStatus = SimStatus.IN_AUCTION });

        await context.Auctions.AddAsync(new Auction
        {
            Id = auctionId,
            AuctionCode = "AUC-B09",
            AuthorId = consultantSellerId,
            SimNumberId = simId,
            AuctionStatus = AuctionStatus.END
        });

        await context.TradeTransactions.AddAsync(new TradeTransaction
        {
            Id = tradeId,
            AuctionId = auctionId,
            SimNumberId = simId,
            BuyerId = buyerId,
            SellerId = consultantSellerId,
            TradeTransactionCode = "TRD-B09",
            TradeTransactionStatus = TradeTransactionStatus.PendingTransfer,
            SimTransfer = new SimTransfer
            {
                Id = Guid.NewGuid(),
                TradeTransactionId = tradeId,
                SimTransferStatus = SimTransferStatus.SELLER_PROOF_SUBMITTED
            }
        });

        await context.TransferProofs.AddAsync(new TransferProof
        {
            Id = proofId,
            AuctionId = auctionId,
            SubmittedByUserId = consultantSellerId,
            ProofType = TransferProofType.SELLER_HANDOVER,
            ProofStatus = ProofStatus.PENDING,
            Version = 1
        });
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var clock = new FakeClock(DateTime.UtcNow);
        var reviewSettings = Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true });
        var assignmentHandler = new TransferProofReviewAssignmentHandlers(
            uow,
            clock,
            reviewSettings,
            NullLogger<TransferProofReviewAssignmentHandlers>.Instance);

        // 1. Consultant who is Seller cannot claim own proof
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => assignmentHandler.Handle(
            new ClaimTransferProofCommand(proofId, consultantSellerId, IsAdmin: false, IsConsultant: true, ExpectedVersion: 1),
            CancellationToken.None));

        // 2. Consultant who is Seller cannot review own proof
        var reviewHandler = new ReviewSimTransferProofCommandHandler(
            uow,
            Mock.Of<ILedgerService>(),
            Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(),
            Mock.Of<IPdfSigningService>(),
            Mock.Of<ICloudStorageService>(),
            Mock.Of<IAuctionDelayQueueService>(),
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            reviewSettings,
            clock);

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => reviewHandler.Handle(
            new ReviewSimTransferProofCommand(proofId, consultantSellerId, true, null, ExpectedVersion: 1, IsAdmin: false, IsConsultant: true),
            CancellationToken.None));

        // 3. Independent staff claims, then Admin tries to reassign back to consultantSellerId -> rejected
        var claimed = await assignmentHandler.Handle(
            new ClaimTransferProofCommand(proofId, independentStaffId, IsAdmin: false, IsConsultant: true, ExpectedVersion: 1),
            CancellationToken.None);
        claimed.AssignedToUserId.Should().Be(independentStaffId);

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => assignmentHandler.Handle(
            new ReassignTransferProofCommand(proofId, adminId, IsAdmin: true, consultantSellerId, "Reassign test", null, claimed.Version),
            CancellationToken.None));
    }

    /* ─── B10: AI Valuation Apply Ownership ─────────────────────────────────── */

    [Fact]
    public async Task B10_ApplyValuationPrice_ShouldRejectOutsiderAndAllowActiveOwner()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var ownerId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();
        var simId = Guid.NewGuid();
        var valuationId = Guid.NewGuid();

        var carrierId = Guid.NewGuid();
        var prefixId = Guid.NewGuid();
        await context.SimCarriers.AddAsync(new SimCarrier { Id = carrierId, CarrierCode = "MBF", CarrierName = "MobiFone" });
        await context.PhonePrefixes.AddAsync(new PhonePrefix { Id = prefixId, PrefixValue = "090", SimCarrierId = carrierId });
        await context.SimNumbers.AddAsync(new SimNumber
        {
            Id = simId,
            PhoneNumber = "0909888999",
            PhonePrefixId = prefixId,
            Price = 1_000_000m,
            SimStatus = SimStatus.AVAILABLE
        });
        await context.SimOwnerships.AddAsync(new SimOwnership
        {
            Id = Guid.NewGuid(),
            SimNumberId = simId,
            UserAccountId = ownerId,
            OwnershipStatus = OwnershipStatus.ACTIVE
        });
        await context.SimValuations.AddAsync(new SimValuation
        {
            Id = valuationId,
            SimNumberId = simId,
            UserAccountId = outsiderId, // Even if outsider requested estimate, they don't own SIM
            SuggestedPrice = 5_000_000m,
            IsActive = true
        });
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var extractor = new Mock<ISimFeatureExtractor>();
        extractor.Setup(e => e.ExtractFeatures(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<float>()))
            .Returns(new SimExtractedFeatures());

        var handler = new ApplyValuationPriceCommandHandler(uow, extractor.Object);

        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            handler.Handle(new ApplyValuationPriceCommand(valuationId, outsiderId, IsAdmin: false), CancellationToken.None));

        (await context.SimNumbers.AsNoTracking().SingleAsync(s => s.Id == simId)).Price.Should().Be(1_000_000m);

        var applied = await handler.Handle(new ApplyValuationPriceCommand(valuationId, ownerId, IsAdmin: false), CancellationToken.None);
        applied.Should().BeTrue();
        (await context.SimNumbers.AsNoTracking().SingleAsync(s => s.Id == simId)).Price.Should().Be(5_000_000m);
    }

    /* ─── B05: Concurrent Party Signatures Share Same Snapshot Hash ─────────── */

    [Fact]
    public async Task B05_ConcurrentPartySignatures_MustSignSameCanonicalSnapshotHash()
    {
        var dbName = $"b05-sign-{Guid.NewGuid():N}";
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var tradeId = Guid.NewGuid();
        var matcher = new HandwrittenSignatureMatcher();
        var pinService = new UserPinService(Mock.Of<IUnitOfWork>(), Options.Create(new SecurityPolicySettings()));
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> strokes =
        [
            new List<SignaturePointDto> { new(10, 10), new(60, 20), new(80, 60) }
        ];
        var serializedStrokes = matcher.SerializeStrokes(strokes);

        using (var seedCtx = TestTrustSimDbContext.CreateInMemory(dbName))
        {
            await seedCtx.UserAccounts.AddRangeAsync(
                new UserAccount
                {
                    Id = buyerId,
                    UserName = "buyer_b05",
                    Email = "buyer_b05@test.vn",
                    TransactionPinHash = pinService.HashPin("123456"),
                    IsActive = true,
                    UserSecurityProfiles =
                    [
                        new UserSecurityProfile
                        {
                            Id = Guid.NewGuid(),
                            UserAccountId = buyerId,
                            IsActive = true,
                            HsmKeyLabel = "hsm-buyer",
                            PublicKey = "PK-BUYER",
                            BaselineSignatureStrokesJson = serializedStrokes,
                            UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE
                        }
                    ]
                },
                new UserAccount
                {
                    Id = sellerId,
                    UserName = "seller_b05",
                    Email = "seller_b05@test.vn",
                    TransactionPinHash = pinService.HashPin("654321"),
                    IsActive = true,
                    UserSecurityProfiles =
                    [
                        new UserSecurityProfile
                        {
                            Id = Guid.NewGuid(),
                            UserAccountId = sellerId,
                            IsActive = true,
                            HsmKeyLabel = "hsm-seller",
                            PublicKey = "PK-SELLER",
                            BaselineSignatureStrokesJson = serializedStrokes,
                            UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE
                        }
                    ]
                });

            var auctionId = Guid.NewGuid();
            var carrierId = Guid.NewGuid();
            var prefixId = Guid.NewGuid();
            var simId = Guid.NewGuid();
            await seedCtx.SimCarriers.AddAsync(new SimCarrier { Id = carrierId, CarrierCode = "VINA", CarrierName = "Vinaphone" });
            await seedCtx.PhonePrefixes.AddAsync(new PhonePrefix { Id = prefixId, PrefixValue = "091", SimCarrierId = carrierId });
            await seedCtx.SimNumbers.AddAsync(new SimNumber
            {
                Id = simId,
                PhoneNumber = "0919000005",
                PhonePrefixId = prefixId,
                SimStatus = SimStatus.IN_AUCTION,
                IsActive = true
            });
            await seedCtx.Auctions.AddAsync(new Auction
            {
                Id = auctionId,
                AuctionCode = "AUC-B05",
                AuthorId = sellerId,
                SimNumberId = simId,
                AuctionStatus = AuctionStatus.END
            });

            await seedCtx.TradeTransactions.AddAsync(new TradeTransaction
            {
                Id = tradeId,
                AuctionId = auctionId,
                SimNumberId = simId,
                BuyerId = buyerId,
                SellerId = sellerId,
                TradeTransactionCode = "TRD-B05",
                TradeTransactionStatus = TradeTransactionStatus.PendingSignature
            });
            await seedCtx.SaveChangesAsync();
        }

        var snapshotStore = new InMemoryAtomicSnapshotStore();
        var renderSeq = 0;
        var pdfMock = new Mock<IPdfContractService>();
        pdfMock.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Encoding.UTF8.GetBytes($"%PDF-1.4-RENDER-{Interlocked.Increment(ref renderSeq)}-{Guid.NewGuid():N}"));

        var mobileSignMock = new Mock<IUserMobileSigningService>();
        mobileSignMock.Setup(m => m.SignDocumentHashAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string label, string hash, CancellationToken _) => $"SIG:{label}:{hash[..8]}");

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<SignContractResultDto> SignPartyAsync(Guid userId, string pin)
        {
            using var ctx = TestTrustSimDbContext.CreateInMemory(dbName);
            var uow = BuildUnitOfWork(ctx);
            var handler = new SignContractInAppCommandHandler(
                uow,
                new UserPinService(uow, Options.Create(new SecurityPolicySettings())),
                mobileSignMock.Object,
                matcher,
                pdfMock.Object,
                Mock.Of<IContractSigningQueueService>(),
                Mock.Of<IAuctionDelayQueueService>(),
                Options.Create(new TradeDeadlineSettings()),
                NullLogger<SignContractInAppCommandHandler>.Instance,
                snapshotStore);

            await barrier.Task;
            return await handler.Handle(
                new SignContractInAppCommand(tradeId, userId, pin, null, strokes, "127.0.0.1", "Test"),
                CancellationToken.None);
        }

        var buyerTask = SignPartyAsync(buyerId, "123456");
        var sellerTask = SignPartyAsync(sellerId, "654321");
        barrier.SetResult();
        var results = await Task.WhenAll(buyerTask, sellerTask);

        results.Should().ContainSingle(r => r.IsFullySigned);

        using var verifyCtx = TestTrustSimDbContext.CreateInMemory(dbName);
        var signatures = await verifyCtx.DigitalSignatures.AsNoTracking().ToListAsync();
        signatures.Should().HaveCount(2);

        var hashes = signatures.Select(s =>
        {
            using var doc = JsonDocument.Parse(s.AuditMetadataJson!);
            return doc.RootElement.GetProperty("SignedDocumentHash").GetString();
        }).Distinct().ToList();

        hashes.Should().ContainSingle();
    }

    /* ─── B15: AI Valuation Job/SSE Ownership ───────────────────────────────── */

    [Fact]
    public async Task B15_ValuationJobStatusAndStream_MustRejectAnotherAccountsJob()
    {
        var ownerId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddScoped(_ => Mock.Of<IMediator>());
        var sp = services.BuildServiceProvider();

        var coordinator = new SimValuationJobCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new SimValuationOptions()),
            NullLogger<SimValuationJobCoordinator>.Instance);

        var job = await coordinator.StartJobAsync(null, "0909123456", ownerId);

        await coordinator.EnsureJobAccessAsync(job.JobId, ownerId, isAdmin: false);
        await Assert.ThrowsAsync<UnauthorizedException>(() => coordinator.EnsureJobAccessAsync(job.JobId, null, isAdmin: false));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => coordinator.EnsureJobAccessAsync(job.JobId, outsiderId, isAdmin: false));
    }

    /* ─── B20: Negative Starting Price Rejected ─────────────────────────────── */

    [Fact]
    public async Task B20_CalculateSellerDeposit_ShouldRejectNegativeAndHandleZeroOrPositive()
    {
        var validator = new CalculateSellerDepositQueryValidator();
        (await validator.ValidateAsync(new CalculateSellerDepositQuery(-1m))).IsValid.Should().BeFalse();
        (await validator.ValidateAsync(new CalculateSellerDepositQuery(0m))).IsValid.Should().BeTrue();
        (await validator.ValidateAsync(new CalculateSellerDepositQuery(10_000_000m))).IsValid.Should().BeTrue();

        var handler = new CalculateSellerDepositQueryHandler(Options.Create(new SellerDepositSettings
        {
            DepositRate = 0.05m,
            MinDepositAmount = 500_000m,
            MaxDepositAmount = 100_000_000m
        }));

        await Assert.ThrowsAsync<BadRequestException>(() =>
            handler.Handle(new CalculateSellerDepositQuery(-1m), CancellationToken.None));

        var positive = await handler.Handle(new CalculateSellerDepositQuery(20_000_000m), CancellationToken.None);
        positive.SellerDepositAmount.Should().Be(1_000_000m);
    }

    /* ─── B17, B18, B19: 5 Imports, Corrupt Workbook, Broadcast Bulk Insert ─── */

    [Fact]
    public async Task B17_B18_B19_ImportsAndBroadcast_ShouldPersistValidWorkbooksRejectDuplicatesAndRejectCorruptFiles()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var uow = BuildUnitOfWork(context);
        var bulkService = new BulkDataService(context);
        var excelService = new ExcelService();
        var csvService = new CsvService();

        // 1. B17: Valid workbooks & duplicate detection across all 5 resources
        var carrierBytes = await excelService.WriteExcelAsync(new[]
        {
            new CarrierExcelRow { CarrierName = "Viettel", CarrierCode = "VIETTEL" },
            new CarrierExcelRow { CarrierName = "Viettel Dup", CarrierCode = "VIETTEL" }
        });
        var carriersHandler = new ImportCarriersCommandHandler(bulkService, excelService, uow, Options.Create(new UploadLimitSettings()));
        var carrierRes = await carriersHandler.Handle(new ImportCarriersCommand(CreateFormFile(carrierBytes, "carriers.xlsx")), CancellationToken.None);
        carrierRes.SuccessCount.Should().Be(1);
        carrierRes.FailedCount.Should().Be(1);

        var categoryBytes = await excelService.WriteExcelAsync(new[]
        {
            new CategoryExcelRow { CategoryCode = "TU_QUY", CategoryName = "Tứ Quý", ValuationMultiplier = 4f, PatternRegex = @"^(\d)\1{3}$", MatchScope = "ANY_BLOCK" }
        });
        var categoriesHandler = new ImportCategoriesCommandHandler(bulkService, excelService, uow, Options.Create(new UploadLimitSettings()));
        var catRes = await categoriesHandler.Handle(new ImportCategoriesCommand(CreateFormFile(categoryBytes, "categories.xlsx")), CancellationToken.None);
        catRes.SuccessCount.Should().Be(1);

        var prefixBytes = await excelService.WriteExcelAsync(new[]
        {
            new PrefixExcelRow { PrefixValue = "098", CarrierCode = "VIETTEL" }
        });
        var prefixesHandler = new ImportPhonePrefixesCommandHandler(bulkService, excelService, uow, Options.Create(new UploadLimitSettings()));
        var prefixRes = await prefixesHandler.Handle(new ImportPhonePrefixesCommand(CreateFormFile(prefixBytes, "prefixes.xlsx")), CancellationToken.None);
        prefixRes.SuccessCount.Should().Be(1);

        var rhythmBytes = await excelService.WriteExcelAsync(new[]
        {
            new FormatRhythmExcelRow { FormatRhythmName = "Mặc định", Value = "3.3.4", Description = "Chuẩn" }
        });
        var rhythmsHandler = new ImportFormatRhythmsCommandHandler(bulkService, excelService, uow, Options.Create(new UploadLimitSettings()));
        var rhythmRes = await rhythmsHandler.Handle(new ImportFormatRhythmsCommand(CreateFormFile(rhythmBytes, "rhythms.xlsx")), CancellationToken.None);
        rhythmRes.SuccessCount.Should().Be(1);

        var simBytes = await excelService.WriteExcelAsync(new[]
        {
            new SimExcelImportRow { PhoneNumber = "0981234567", CarrierCode = "VIETTEL", FormatRhythmName = "Mặc định" }
        });
        var simsHandler = new ImportSimsCommandHandler(bulkService, excelService, csvService, uow);
        var simRes = await simsHandler.Handle(new ImportSimsCommand(CreateFormFile(simBytes, "sims.xlsx"), Guid.NewGuid()), CancellationToken.None);
        simRes.SuccessCount.Should().Be(1);

        // 2. B18: Corrupt workbook returns BadRequestException (400), not 500
        var corruptBytes = Encoding.UTF8.GetBytes("this-is-not-a-valid-xlsx-file");
        await Assert.ThrowsAsync<BadRequestException>(() =>
            carriersHandler.Handle(new ImportCarriersCommand(CreateFormFile(corruptBytes, "broken.xlsx")), CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            categoriesHandler.Handle(new ImportCategoriesCommand(CreateFormFile(corruptBytes, "broken.xlsx")), CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            prefixesHandler.Handle(new ImportPhonePrefixesCommand(CreateFormFile(corruptBytes, "broken.xlsx")), CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            rhythmsHandler.Handle(new ImportFormatRhythmsCommand(CreateFormFile(corruptBytes, "broken.xlsx")), CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            simsHandler.Handle(new ImportSimsCommand(CreateFormFile(corruptBytes, "broken.xlsx"), Guid.NewGuid()), CancellationToken.None));

        // 3. B19: Broadcast notification persists for active USER role
        await context.UserAccounts.AddRangeAsync(
            new UserAccount { Id = Guid.NewGuid(), UserName = "u1", Email = "u1@test.vn", Role = UserRole.USER, IsActive = true, IsDeleted = false },
            new UserAccount { Id = Guid.NewGuid(), UserName = "u2", Email = "u2@test.vn", Role = UserRole.USER, IsActive = true, IsDeleted = false },
            new UserAccount { Id = Guid.NewGuid(), UserName = "adm", Email = "adm@test.vn", Role = UserRole.ADMIN, IsActive = true, IsDeleted = false });
        await context.SaveChangesAsync();

        var broadcastHandler = new BroadcastNotificationCommandHandler(bulkService, uow, Options.Create(new QueryLimitSettings()));
        var sentCount = await broadcastHandler.Handle(
            new BroadcastNotificationCommand("Thông báo bảo trì", "Nội dung hợp lệ", null, UserRole.USER),
            CancellationToken.None);
        sentCount.Should().Be(2);
        (await context.Notifications.CountAsync()).Should().Be(2);
    }

    /* ─── B22: Document ingestion uses IServiceScopeFactory & sets FAILED fallback ─ */

    [Fact]
    public async Task B22_DocumentIngestionHandlers_MustSurviveRequestScopeDisposalAndMarkFailedOnError()
    {
        var dbName = $"b22-doc-ingest-{Guid.NewGuid():N}";
        await using var setupCtx = TestTrustSimDbContext.CreateInMemory(dbName);
        var uowSetup = BuildUnitOfWork(setupCtx);

        var ingestionMock = new Mock<IDocumentIngestionService>();
        ingestionMock
            .Setup(s => s.IngestDocumentAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated background URL failure"));
        ingestionMock
            .Setup(s => s.IngestDocumentFromStreamAsync(It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated background stream failure"));

        var services = new ServiceCollection();
        services.AddScoped(_ => TestTrustSimDbContext.CreateInMemory(dbName));
        services.AddScoped<IUnitOfWork>(sp => BuildUnitOfWork(sp.GetRequiredService<TestTrustSimDbContext>()));
        services.AddScoped(_ => ingestionMock.Object);
        await using var rootProvider = services.BuildServiceProvider();
        var scopeFactory = rootProvider.GetRequiredService<IServiceScopeFactory>();

        var ingestHandler = new IngestDocumentCommandHandler(
            uowSetup,
            scopeFactory,
            NullLogger<IngestDocumentCommandHandler>.Instance);

        var urlDoc = await ingestHandler.Handle(
            new IngestDocumentCommand("Doc URL", "https://example.invalid/doc", DocumentType.GENERAL),
            CancellationToken.None);

        var uploadHandler = new UploadDocumentCommandHandler(
            uowSetup,
            scopeFactory,
            Mock.Of<IPdfFontValidatorService>(),
            NullLogger<UploadDocumentCommandHandler>.Instance);

        var textFile = CreateFormFile(Encoding.UTF8.GetBytes("Sample RAG content"), "sample.txt", "text/plain");
        var uploadDoc = await uploadHandler.Handle(
            new UploadDocumentCommand("Doc File", textFile, DocumentType.GENERAL),
            CancellationToken.None);

        // Dispose setup scope immediately (like ASP.NET Core finishing 202 response)
        await setupCtx.DisposeAsync();

        // Poll until both background tasks update their documents to FAILED via independent scopes
        Document? finalUrlDoc = null;
        Document? finalUploadDoc = null;
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(50);
            await using var checkCtx = TestTrustSimDbContext.CreateInMemory(dbName);
            finalUrlDoc = await checkCtx.Documents.FirstOrDefaultAsync(d => d.Id == urlDoc.DocumentId);
            finalUploadDoc = await checkCtx.Documents.FirstOrDefaultAsync(d => d.Id == uploadDoc.DocumentId);
            if (finalUrlDoc?.Status == DocumentStatus.FAILED && finalUploadDoc?.Status == DocumentStatus.FAILED)
                break;
        }

        finalUrlDoc.Should().NotBeNull();
        finalUrlDoc!.Status.Should().Be(DocumentStatus.FAILED);
        finalUrlDoc.ErrorMessage.Should().Contain("Simulated background URL failure");

        finalUploadDoc.Should().NotBeNull();
        finalUploadDoc!.Status.Should().Be(DocumentStatus.FAILED);
        finalUploadDoc.ErrorMessage.Should().Contain("Simulated background stream failure");
    }

    /* ─── B02: AdminAdjustBalance posts balanced double-entry ledger & reconciles ─ */

    [Fact]
    public async Task B02_AdminAdjustBalance_MustCreateBalancedLedgerJournalAndReconcileCleanly()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var userId = Guid.NewGuid();
        var user = new UserAccount
        {
            Id = userId,
            UserName = "b02_user",
            Email = "b02@test.vn",
            Role = UserRole.USER,
            IsActive = true,
            IsDeleted = false
        };
        var wallet = new Wallet
        {
            Id = Guid.NewGuid(),
            UserAccountId = userId,
            AvailableBalance = 0m,
            LockedBalance = 0m,
            WalletStatus = WalletStatus.ACTIVE
        };
        await context.UserAccounts.AddAsync(user);
        await context.Wallets.AddAsync(wallet);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var ledger = new DoubleEntryLedgerService(uow, signer, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));
        var verifier = new LedgerIntegrityVerifier(uow, signer, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings()));
        var handler = new AdminAdjustBalanceCommandHandler(uow, ledger);

        var okCredit = await handler.Handle(new AdminAdjustBalanceCommand(wallet.Id, 250_000m, "Bù lỗi đối soát", Guid.NewGuid()), CancellationToken.None);
        okCredit.Should().BeTrue();

        var okDebit = await handler.Handle(new AdminAdjustBalanceCommand(wallet.Id, -100_000m, "Thu hồi điều chỉnh dư", Guid.NewGuid()), CancellationToken.None);
        okDebit.Should().BeTrue();

        await Assert.ThrowsAsync<BadRequestException>(() =>
            handler.Handle(new AdminAdjustBalanceCommand(wallet.Id, -500_000m, "Vượt số dư", Guid.NewGuid()), CancellationToken.None));

        var updatedWallet = await context.Wallets.FirstAsync(w => w.Id == wallet.Id);
        updatedWallet.AvailableBalance.Should().Be(150_000m);
        updatedWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);

        var journals = await context.LedgerJournals.Include(j => j.Entries).ToListAsync();
        journals.Should().HaveCount(2);
        journals.Should().OnlyContain(j => j.TransactionType == LedgerTransactionType.ADMIN_ADJUSTMENT);

        var audit = await verifier.GenerateFullAuditReportAsync(CancellationToken.None);
        audit.IsChainValid.Should().BeTrue();
        audit.IsSignatureValid.Should().BeTrue();
        audit.IsBalanceReconciled.Should().BeTrue();
        audit.IsAccountingEquationBalanced.Should().BeTrue();
        updatedWallet.WalletStatus.Should().Be(WalletStatus.ACTIVE);
    }

    /* ─── B16: VerifyIntegrity enforces trade party or admin authorization ───── */

    [Fact]
    public async Task B16_VerifyIntegrity_MustRejectOutsiderWith403AndAllowTradeParty()
    {
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();
        var tradeId = Guid.NewGuid();

        var trade = new TradeTransaction
        {
            Id = tradeId,
            BuyerId = buyerId,
            SellerId = sellerId,
            TradeTransactionCode = "TRD-B16-TEST",
            TransferContract = new TransferContract
            {
                Id = Guid.NewGuid(),
                TradeTransactionId = tradeId,
                ContractStatus = ContractStatus.DRAFT,
                DocumentHash = "secret-hash-value"
            }
        };

        var tradeRepoMock = new Mock<ITradeTransactionRepository>();
        tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);
        var uowMock = new Mock<IUnitOfWork>();
        uowMock.Setup(u => u.TradeTransactions).Returns(tradeRepoMock.Object);

        ContractsController BuildController(Guid actorId, string role)
        {
            var currentUserMock = new Mock<ICurrentUserService>();
            currentUserMock.Setup(u => u.UserId).Returns(actorId);
            currentUserMock.Setup(u => u.Role).Returns(role);
            currentUserMock.Setup(u => u.IsAuthenticated).Returns(true);

            var sp = new ServiceCollection()
                .AddScoped(_ => uowMock.Object)
                .AddScoped(_ => currentUserMock.Object)
                .BuildServiceProvider();

            return new ContractsController
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { RequestServices = sp }
                }
            };
        }

        var outsiderResult = await BuildController(outsiderId, "USER")
            .VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest("0000"));
        var forbidden = outsiderResult.Should().BeOfType<ObjectResult>().Subject;
        forbidden.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        var buyerResult = await BuildController(buyerId, "USER")
            .VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest("0000"));
        buyerResult.Should().BeOfType<OkObjectResult>();
    }

    /* ─── B08: Admin cannot review own eKYC verification ───────────────────── */

    [Fact]
    public async Task B08_ReviewKyc_MustRejectAdminSelfApprovalAndRejection()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var adminId = Guid.NewGuid();
        var adminUser = new UserAccount
        {
            Id = adminId,
            UserName = "b08_admin",
            Email = "b08_admin@test.vn",
            Role = UserRole.ADMIN,
            IsActive = true,
            IsDeleted = false
        };
        var profile = new UserProfile
        {
            Id = Guid.NewGuid(),
            UserAccountId = adminId,
            UserAccount = adminUser,
            FullName = "Admin Self",
            IdentityNumber = "001099000123",
            VerificationStatus = VerificationStatus.PENDING_VERIFICATION
        };
        var verification = new IdentityVerification
        {
            Id = Guid.NewGuid(),
            UserProfileId = profile.Id,
            UserProfile = profile,
            VerificationStatus = VerificationStatus.PENDING_VERIFICATION,
            UserConfirmedAt = DateTime.UtcNow,
            ReviewedDataJson = "{\"FullName\":\"Admin Self\",\"IdentityNumber\":\"001099000123\",\"DateOfBirth\":\"1990-01-01\",\"Address\":\"HN\"}"
        };

        await context.UserAccounts.AddAsync(adminUser);
        await context.UserProfiles.AddAsync(profile);
        await context.IdentityVerifications.AddAsync(verification);
        await context.SaveChangesAsync();

        var handler = new ReviewKycCommandHandler(BuildUnitOfWork(context));

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => handler.Handle(
            new ReviewKycCommand(VerificationStatus.VERIFIED, null, verification.Id, adminId, verification.ReviewVersion, true),
            CancellationToken.None));

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => handler.Handle(
            new ReviewKycCommand(VerificationStatus.REJECTED, "Self reject", verification.Id, adminId, verification.ReviewVersion, false),
            CancellationToken.None));
    }

    /* ─── B24: SimulateTamperTest detects tampering without DB mutation ─────── */

    [Fact]
    public async Task B24_SimulateTamperTest_MustDetectTamperInMemoryWithoutMutatingDatabase()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var wallet = new Wallet
        {
            Id = Guid.NewGuid(),
            UserAccountId = Guid.NewGuid(),
            AvailableBalance = 0m,
            LockedBalance = 0m,
            WalletStatus = WalletStatus.ACTIVE
        };
        await context.Wallets.AddAsync(wallet);
        await context.SaveChangesAsync();

        var uow = BuildUnitOfWork(context);
        var signer = new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);
        var ledger = new DoubleEntryLedgerService(uow, signer, NullLogger<DoubleEntryLedgerService>.Instance, Options.Create(new AuctionDefaultSettings()));
        var verifier = new LedgerIntegrityVerifier(uow, signer, NullLogger<LedgerIntegrityVerifier>.Instance, Options.Create(new QueryLimitSettings()));

        await ledger.PostDepositAsync(wallet.Id, 1_000_000m, "DEP-B24", "EXT-B24", cancellationToken: CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);

        var tamperHandler = new SimulateTamperTestCommandHandler(uow, verifier, ledger);
        var simResult = await tamperHandler.Handle(new SimulateTamperTestCommand(1, 99_000_000m), CancellationToken.None);

        simResult.DetectionStatus.Should().Be("RED - TAMPER DETECTED");
        simResult.OriginalAmount.Should().Be(1_000_000m);
        simResult.TamperedAmount.Should().Be(99_000_000m);
        simResult.VerificationReport.IsChainValid.Should().BeFalse();
        simResult.VerificationReport.Anomalies.Should().NotBeEmpty();

        // Confirm real persisted ledger chain remains completely intact
        var postVerify = await verifier.VerifyChainAsync(1, 10000, CancellationToken.None);
        postVerify.IsChainValid.Should().BeTrue();
        postVerify.IsSignatureValid.Should().BeTrue();
    }
}

[ApiController]
[Route("api/test-auth-probe")]
public sealed class TestAuthProbeController : ControllerBase
{
    [HttpGet("me")]
    [Authorize]
    public IActionResult Me() => Ok(new { ok = true });

    [HttpGet("admin")]
    [Authorize(Roles = "ADMIN")]
    public IActionResult AdminOnly() => Ok(new { admin = true });
}
