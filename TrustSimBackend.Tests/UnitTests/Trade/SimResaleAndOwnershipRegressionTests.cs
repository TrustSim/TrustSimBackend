using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Ai.Commands;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Commands;
using TrustSimBackend.Application.Features.Auction.DTOs.Requests;
using TrustSimBackend.Application.Features.Auction.Factory;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Auction.Strategies;
using TrustSimBackend.Application.Features.Sim.Commands;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Application.Features.Sim.Queries;
using TrustSimBackend.Application.Features.Trade.Helpers;
using TrustSimBackend.Domain.Entities.Ai;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Tests.Common;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Trade;

/// <summary>
/// Regression tests cho kế hoạch SIM-01..SIM-06:
/// - Sau chuyển nhượng hoàn tất, chủ mới là ACTIVE + VERIFIED, SIM về AVAILABLE và có thể định giá/sửa giá/tạo đấu giá lại.
/// - Chủ cũ (ENDED) bị chặn (ForbiddenAccessException).
/// - Tái kích hoạt / retry không tạo trùng bản ghi SimVerification.
/// - SIM đang SUSPENDED / có phiên đấu giá / có giao dịch hoặc tranh chấp mở không về AVAILABLE và bị chặn bán lại / sửa giá.
/// - GetMySimsQueryHandler trả đúng AcquisitionType = AUCTION_TRANSFER.
/// </summary>
public class SimResaleAndOwnershipRegressionTests
{
    private static IUnitOfWork BuildUnitOfWork(TestTrustSimDbContext context)
    {
        var services = new ServiceCollection();
        services.AddScoped<TrustSimDbContext>(_ => context);
        services.AddScoped<ISimCarrierRepository, SimCarrierRepository>();
        services.AddScoped<ISimCategoryRepository, SimCategoryRepository>();
        services.AddScoped<ISimCategoryMappingRepository, SimCategoryMappingRepository>();
        services.AddScoped<IPhonePrefixRepository, PhonePrefixRepository>();
        services.AddScoped<IFormatRhythmRepository, FormatRhythmRepository>();
        services.AddScoped<ISimNumberRepository, SimNumberRepository>();
        services.AddScoped<ISimRepository, SimRepository>();
        services.AddScoped<ISimOwnershipRepository, SimOwnershipRepository>();
        services.AddScoped<ISimVerificationRepository, SimVerificationRepository>();
        services.AddScoped<ISimValuationRepository, SimValuationRepository>();
        services.AddScoped<IAuctionRepository, AuctionRepository>();
        services.AddScoped<IAuctionTransactionRepository, AuctionTransactionRepository>();
        services.AddScoped<ITradeTransactionRepository, TradeTransactionRepository>();
        services.AddScoped<IWalletRepository, WalletRepository>();
        services.AddScoped<IUserAccountRepository, UserAccountRepository>();
        var sp = services.BuildServiceProvider();
        return new UnitOfWork(context, sp);
    }

    private static CreateAuctionCommandHandler BuildCreateAuctionHandler(IUnitOfWork uow)
    {
        var factory = new AuctionFactory([new EnglishAuctionStrategy(Options.Create(new AuctionDefaultSettings()))]);
        var notifier = new Mock<IAuctionRealtimeNotifier>();
        var delayQueue = new Mock<IAuctionDelayQueueService>();
        var ledger = new Mock<ILedgerService>();
        ledger.Setup(l => l.PostSellerListingDepositLockAsync(
                It.IsAny<Guid>(),
                It.IsAny<decimal>(),
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LedgerJournal { Id = Guid.NewGuid(), JournalCode = "JRN-RESALE-TEST" });

        var depositOptions = Options.Create(new SellerDepositSettings
        {
            DepositRate = 0.10m,
            MinDepositAmount = 50_000m,
            MaxDepositAmount = 5_000_000m
        });
        return new CreateAuctionCommandHandler(
            uow,
            factory,
            notifier.Object,
            delayQueue.Object,
            ledger.Object,
            depositOptions);
    }

    private static CreateAuctionCommand BuildCreateAuctionCommand(Guid simId, Guid authorId)
    {
        var now = DateTime.UtcNow;
        return new CreateAuctionCommand(
            SimNumberId: simId,
            AuctionType: AuctionType.ENGLISH,
            StartingPrice: 5_000_000m,
            ReservePrice: 6_000_000m,
            StartAt: now.AddHours(2),
            EndAt: now.AddHours(6),
            RegistrationStartAt: now.AddMinutes(5),
            RegistrationEndAt: now.AddHours(1),
            MinimumBidIncrement: 200_000m,
            AuthorId: authorId);
    }

    private static async Task<(Guid SimId, Guid SellerId, Guid BuyerId, Guid ValuationId, Guid CompletedTradeId)> SeedTransferredSimScenarioAsync(
        TestTrustSimDbContext context)
    {
        var carrierId = Guid.NewGuid();
        var prefixId = Guid.NewGuid();
        var simId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var valuationId = Guid.NewGuid();
        var completedTradeId = Guid.NewGuid();

        await context.SimCarriers.AddAsync(new SimCarrier { Id = carrierId, CarrierCode = "VTL", CarrierName = "Viettel" });
        await context.PhonePrefixes.AddAsync(new PhonePrefix { Id = prefixId, PrefixValue = "098", SimCarrierId = carrierId });
        await context.SimNumbers.AddAsync(new SimNumber
        {
            Id = simId,
            PhoneNumber = "0988889999",
            PhonePrefixId = prefixId,
            Price = 10_000_000m,
            SimStatus = SimStatus.TRANSFERRING
        });
        await context.SimOwnerships.AddAsync(new SimOwnership
        {
            Id = Guid.NewGuid(),
            SimNumberId = simId,
            UserAccountId = sellerId,
            OwnershipStatus = OwnershipStatus.ACTIVE,
            AcquistionType = AcquistionType.INITIAL_VERIFICATION
        });
        await context.Wallets.AddAsync(new Wallet
        {
            Id = Guid.NewGuid(),
            UserAccountId = buyerId,
            AvailableBalance = 20_000_000m
        });
        await context.SimValuations.AddAsync(new SimValuation
        {
            Id = valuationId,
            SimNumberId = simId,
            UserAccountId = buyerId,
            SuggestedPrice = 15_000_000m,
            IsActive = true
        });
        await context.SaveChangesAsync();

        return (simId, sellerId, buyerId, valuationId, completedTradeId);
    }

    [Fact]
    public async Task SIM01_SIM02_TransferCompletion_ShouldMakeBuyerActiveVerifiedAvailable_AndAllowValuationPriceUpdateAndResale()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (simId, sellerId, buyerId, valuationId, completedTradeId) = await SeedTransferredSimScenarioAsync(context);
        var uow = BuildUnitOfWork(context);
        var now = DateTime.UtcNow;

        // 1. Hoàn tất chuyển quyền sở hữu & cập nhật trạng thái SIM
        var buyerOwnership = await SimTransferOwnershipHelper.TransferOwnershipToBuyerAsync(
            uow, simId, buyerId, "AUCTION_TRANSFER_APPROVED", now, CancellationToken.None);

        var sim = await uow.SimNumbers.GetByIdAsync(simId, CancellationToken.None);
        sim!.SimStatus = await SimTransferOwnershipHelper.ResolvePostTransferSimStatusAsync(
            uow, sim, completedTradeId, CancellationToken.None);
        uow.SimNumbers.Update(sim);
        await uow.SaveChangesAsync(CancellationToken.None);

        // Assert SIM-01: Chủ cũ ENDED, chủ mới ACTIVE + VERIFIED, SIM về AVAILABLE
        var ownerships = await context.SimOwnerships.AsNoTracking().Where(o => o.SimNumberId == simId).ToListAsync();
        ownerships.Single(o => o.UserAccountId == sellerId).OwnershipStatus.Should().Be(OwnershipStatus.ENDED);
        ownerships.Single(o => o.UserAccountId == buyerId).OwnershipStatus.Should().Be(OwnershipStatus.ACTIVE);
        ownerships.Single(o => o.UserAccountId == buyerId).AcquistionType.Should().Be(AcquistionType.AUCTION_TRANSFER);

        var verifications = await context.SimVerifications.AsNoTracking().Where(v => v.SimOwnershipId == buyerOwnership.Id).ToListAsync();
        verifications.Should().ContainSingle(v => v.VerificationStatus == VerificationStatus.VERIFIED);

        (await context.SimNumbers.AsNoTracking().SingleAsync(s => s.Id == simId)).SimStatus.Should().Be(SimStatus.AVAILABLE);

        // Assert GetMySimsQueryHandler trả AcquisitionType = AUCTION_TRANSFER cho chủ mới
        var mySimsHandler = new GetMySimsQueryHandler(uow);
        var mySims = await mySimsHandler.Handle(
            new GetMySimsQuery(new MySimsQueryFilter()) { UserAccountId = buyerId },
            CancellationToken.None);
        mySims.Items.Should().ContainSingle();
        mySims.Items[0].AcquisitionType.Should().Be(AcquistionType.AUCTION_TRANSFER);
        mySims.Items[0].AcquisitionTypeName.Should().Be("AUCTION_TRANSFER");
        mySims.Items[0].SimStatus.Should().Be(SimStatus.AVAILABLE);

        // Assert SIM-02: Chủ mới áp dụng định giá AI, sửa giá SIM và tạo phiên đấu giá bán lại thành công
        var extractor = new Mock<ISimFeatureExtractor>();
        extractor.Setup(e => e.ExtractFeatures(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<float>()))
            .Returns(new SimExtractedFeatures());

        var applyHandler = new ApplyValuationPriceCommandHandler(uow, extractor.Object);
        var applied = await applyHandler.Handle(new ApplyValuationPriceCommand(valuationId, buyerId, IsAdmin: false), CancellationToken.None);
        applied.Should().BeTrue();
        (await context.SimNumbers.AsNoTracking().SingleAsync(s => s.Id == simId)).Price.Should().Be(15_000_000m);

        var updatePriceHandler = new UpdateSimPriceCommandHandler(uow);
        var updatedSim = await updatePriceHandler.Handle(new UpdateSimPriceCommand(simId, 18_000_000m, buyerId, IsAdmin: false), CancellationToken.None);
        updatedSim.Price.Should().Be(18_000_000m);

        var createAuctionHandler = BuildCreateAuctionHandler(uow);
        var createdAuction = await createAuctionHandler.Handle(BuildCreateAuctionCommand(simId, buyerId), CancellationToken.None);
        createdAuction.Should().NotBeNull();
        createdAuction.SimNumberId.Should().Be(simId);
        (await context.SimNumbers.AsNoTracking().SingleAsync(s => s.Id == simId)).SimStatus.Should().Be(SimStatus.IN_AUCTION);
    }

    [Fact]
    public async Task SIM03_OldOwnerAfterTransfer_ShouldBeBlockedFromApplyValuationUpdatePriceAndCreateAuction()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (simId, sellerId, buyerId, valuationId, completedTradeId) = await SeedTransferredSimScenarioAsync(context);
        var uow = BuildUnitOfWork(context);

        await SimTransferOwnershipHelper.TransferOwnershipToBuyerAsync(
            uow, simId, buyerId, "AUCTION_TRANSFER_APPROVED", DateTime.UtcNow, CancellationToken.None);
        var sim = await uow.SimNumbers.GetByIdAsync(simId, CancellationToken.None);
        sim!.SimStatus = await SimTransferOwnershipHelper.ResolvePostTransferSimStatusAsync(
            uow, sim, completedTradeId, CancellationToken.None);
        uow.SimNumbers.Update(sim);
        await uow.SaveChangesAsync(CancellationToken.None);

        var extractor = new Mock<ISimFeatureExtractor>();
        extractor.Setup(e => e.ExtractFeatures(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<float>()))
            .Returns(new SimExtractedFeatures());

        var applyHandler = new ApplyValuationPriceCommandHandler(uow, extractor.Object);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            applyHandler.Handle(new ApplyValuationPriceCommand(valuationId, sellerId, IsAdmin: false), CancellationToken.None));

        var updatePriceHandler = new UpdateSimPriceCommandHandler(uow);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            updatePriceHandler.Handle(new UpdateSimPriceCommand(simId, 12_000_000m, sellerId, IsAdmin: false), CancellationToken.None));

        var createAuctionHandler = BuildCreateAuctionHandler(uow);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            createAuctionHandler.Handle(BuildCreateAuctionCommand(simId, sellerId), CancellationToken.None));
    }

    [Fact]
    public async Task SIM04_SIM05_RetryOrExistingActiveBuyerOwnership_ShouldBeIdempotentWithSingleVerifiedRecord()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (simId, _, buyerId, _, _) = await SeedTransferredSimScenarioAsync(context);
        var uow = BuildUnitOfWork(context);
        var now = DateTime.UtcNow;

        // Lần 1: chuyển quyền cho buyer
        var firstOwnership = await SimTransferOwnershipHelper.TransferOwnershipToBuyerAsync(
            uow, simId, buyerId, "AUCTION_TRANSFER_APPROVED", now, CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);

        // Lần 2 (retry): gọi lại trên cùng buyer đã ACTIVE + VERIFIED -> không tạo trùng ownership hoặc verification
        var secondOwnership = await SimTransferOwnershipHelper.TransferOwnershipToBuyerAsync(
            uow, simId, buyerId, "AUCTION_TRANSFER_APPROVED", now.AddMinutes(1), CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);

        secondOwnership.Id.Should().Be(firstOwnership.Id);
        var activeBuyerOwnerships = await context.SimOwnerships.AsNoTracking()
            .Where(o => o.SimNumberId == simId && o.OwnershipStatus == OwnershipStatus.ACTIVE)
            .ToListAsync();
        activeBuyerOwnerships.Should().ContainSingle(o => o.UserAccountId == buyerId);

        var verifications = await context.SimVerifications.AsNoTracking()
            .Where(v => v.SimOwnershipId == firstOwnership.Id)
            .ToListAsync();
        verifications.Should().ContainSingle(v => v.VerificationStatus == VerificationStatus.VERIFIED);
    }

    [Fact]
    public async Task SIM06_SuspendedOrOpenDisputeOrActiveTrade_ShouldNotBecomeAvailableAndShouldBlockResaleAndPriceEdit()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        var (simId, _, buyerId, valuationId, completedTradeId) = await SeedTransferredSimScenarioAsync(context);
        var uow = BuildUnitOfWork(context);

        await SimTransferOwnershipHelper.TransferOwnershipToBuyerAsync(
            uow, simId, buyerId, "AUCTION_TRANSFER_APPROVED", DateTime.UtcNow, CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);

        // Case A: SIM bị SUSPENDED -> ResolvePostTransferSimStatusAsync giữ nguyên SUSPENDED, chặn sửa giá & đấu giá
        var sim = await uow.SimNumbers.GetByIdAsync(simId, CancellationToken.None);
        sim!.SimStatus = SimStatus.SUSPENDED;
        uow.SimNumbers.Update(sim);
        await uow.SaveChangesAsync(CancellationToken.None);

        var statusWhenSuspended = await SimTransferOwnershipHelper.ResolvePostTransferSimStatusAsync(
            uow, sim, completedTradeId, CancellationToken.None);
        statusWhenSuspended.Should().Be(SimStatus.SUSPENDED);

        var createAuctionHandler = BuildCreateAuctionHandler(uow);
        await Assert.ThrowsAsync<BadRequestException>(() =>
            createAuctionHandler.Handle(BuildCreateAuctionCommand(simId, buyerId), CancellationToken.None));

        var updatePriceHandler = new UpdateSimPriceCommandHandler(uow);
        await Assert.ThrowsAsync<BadRequestException>(() =>
            updatePriceHandler.Handle(new UpdateSimPriceCommand(simId, 20_000_000m, buyerId, IsAdmin: false), CancellationToken.None));

        // Case B: SIM đang TRANSFERRING và có tranh chấp mở trên giao dịch khác -> không đưa về AVAILABLE
        sim.SimStatus = SimStatus.TRANSFERRING;
        uow.SimNumbers.Update(sim);
        var otherTradeId = Guid.NewGuid();
        await context.TradeTransactions.AddAsync(new TradeTransaction
        {
            Id = otherTradeId,
            AuctionId = Guid.NewGuid(),
            SimNumberId = simId,
            SellerId = buyerId,
            BuyerId = Guid.NewGuid(),
            TradeTransactionStatus = TradeTransactionStatus.Disputed
        });
        await context.DisputeTickets.AddAsync(new DisputeTicket
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = otherTradeId,
            ComplainantId = buyerId,
            Reason = "Kiểm thử tranh chấp mở",
            Status = DisputeStatus.OPEN
        });
        await context.SaveChangesAsync(CancellationToken.None);

        var statusWithOpenDispute = await SimTransferOwnershipHelper.ResolvePostTransferSimStatusAsync(
            uow, sim, completedTradeId, CancellationToken.None);
        statusWithOpenDispute.Should().Be(SimStatus.TRANSFERRING);

        // Ngay cả khi trạng thái SIM đang là AVAILABLE, guard tranh chấp mở vẫn chặn áp giá, sửa giá và tạo đấu giá
        sim.SimStatus = SimStatus.AVAILABLE;
        uow.SimNumbers.Update(sim);
        await context.SaveChangesAsync(CancellationToken.None);

        var extractor = new Mock<ISimFeatureExtractor>();
        extractor.Setup(e => e.ExtractFeatures(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<float>()))
            .Returns(new SimExtractedFeatures());
        var applyHandler = new ApplyValuationPriceCommandHandler(uow, extractor.Object);

        await Assert.ThrowsAsync<BadRequestException>(() =>
            applyHandler.Handle(new ApplyValuationPriceCommand(valuationId, buyerId, IsAdmin: false), CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            updatePriceHandler.Handle(new UpdateSimPriceCommand(simId, 20_000_000m, buyerId, IsAdmin: false), CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            createAuctionHandler.Handle(BuildCreateAuctionCommand(simId, buyerId), CancellationToken.None));
    }
}
