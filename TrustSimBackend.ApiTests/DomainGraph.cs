using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

/// <summary>Explicit DB preconditions. Seeding a state never counts as HTTP coverage of the transition that created it.</summary>
public record DomainGraph(Guid AuctionId, Guid SimId, Guid TradeId, Guid TransferId, Guid ContractId, string TradeCode)
{
    public async Task HoldEscrow(ApiHost host, decimal amount = 1000000)
    {
        await Fund(host, "buyer", amount);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var escrow = new Escrow { Id = Guid.NewGuid(), TradeTransactionId = TradeId, EscrowAmount = amount, EscrowStatus = EscrowStatus.HELD };
        db.Escrows.Add(escrow); await db.SaveChangesAsync();
        var walletId = await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.Id).SingleAsync();
        await scope.ServiceProvider.GetRequiredService<ILedgerService>().PostEscrowHoldAsync(walletId, amount, 0, escrow.Id); await db.SaveChangesAsync();
    }
    public static async Task EnableSigning(ApiHost host, string actor)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var id = host.Users[actor];
        await db.UserProfiles.Where(x => x.UserAccountId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.VerificationStatus, VerificationStatus.VERIFIED));
        using var client = await host.Login(actor);
        if (!await db.UserAccounts.AnyAsync(x => x.Id == id && x.TransactionPinHash != null))
            Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/Users/me/pin/setup", new { pin = SignatureBusinessTests.Pin })).StatusCode);
        if (!await db.UserSecurityProfiles.AnyAsync(x => x.UserAccountId == id && x.IsActive))
            Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/Users/me/signatures", SignatureBusinessTests.CreateSignature("Scenario signature"))).StatusCode);
    }
    public static async Task Fund(ApiHost host, string actor, decimal amount = 10000000)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var wallet = await db.Wallets.SingleAsync(x => x.UserAccountId == host.Users[actor]);
        await scope.ServiceProvider.GetRequiredService<ILedgerService>().PostDepositAsync(wallet.Id, amount, "GRAPH" + Guid.NewGuid().ToString("N"), null); await db.SaveChangesAsync();
    }
    public static async Task<DomainGraph> Create(ApiHost host, TradeTransactionStatus state = TradeTransactionStatus.PendingTransfer, AuctionType type = AuctionType.ENGLISH)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var prefix = await db.PhonePrefixes.FirstOrDefaultAsync(x => x.PrefixValue == "095")
            ?? new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "095", SimCarrier = new SimCarrier { Id = Guid.NewGuid(), CarrierCode = "T" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), CarrierName = "Synthetic Network" } };
        var sim = new SimNumber { Id = Guid.NewGuid(), PhonePrefix = prefix, PhoneNumber = "095" + Random.Shared.Next(1000000, 9999999), SimStatus = SimStatus.IN_AUCTION };
        sim.SimOwnerships.Add(new SimOwnership { Id = Guid.NewGuid(), UserAccountId = host.Users["seller"], OwnershipStatus = OwnershipStatus.ACTIVE });
        var now = DateTime.UtcNow;
        var auction = new Auction { Id = Guid.NewGuid(), AuctionCode = "TEST" + Guid.NewGuid().ToString("N"), AuthorId = host.Users["seller"], SimNumber = sim, AuctionType = type,
            AuctionStatus = AuctionStatus.ACTIVE, StartingPrice = 1000000, CurrentPrice = 1000000, ReservePrice = 500000,
            RegistrationStartAt = now.AddHours(-2), RegistrationEndAt = now.AddHours(-1), StartAt = now.AddMinutes(-10), EndAt = now.AddHours(1),
            AuctionRule = new AuctionRule { Id = Guid.NewGuid(), DepositAmount = 100000, MinimumBidIncrement = 100000, DutchDecreaseAmount = 10000, DutchDecreaseIntervalSeconds = 60,
                MaximumBidCountPerParticipant = 50, MaximumBidCountPerMinute = 10 } };
        var code = "TRD-TEST-" + Guid.NewGuid().ToString("N");
        var trade = new TradeTransaction { Id = Guid.NewGuid(), TradeTransactionCode = code, Auction = auction, SimNumber = sim, SellerId = host.Users["seller"], BuyerId = host.Users["buyer"], TradeTransactionStatus = state,
            SigningDeadline = now.AddDays(1), TransferDeadline = now.AddDays(2), EscrowDeadline = now.AddDays(1), LiquidationDeadline = now.AddDays(2) };
        var transfer = new SimTransfer { Id = Guid.NewGuid(), TradeTransaction = trade, Deadline = now.AddDays(2), SimTransferStatus = SimTransferStatus.PENDING_SELLER_ACTION };
        var contract = new TransferContract { Id = Guid.NewGuid(), TradeTransaction = trade, ContractStatus = ContractStatus.DRAFT };
        trade.SimTransfer = transfer; trade.TransferContract = contract;
        db.TradeTransactions.Add(trade); await db.SaveChangesAsync();
        return new(auction.Id, sim.Id, trade.Id, transfer.Id, contract.Id, code);
    }
}
