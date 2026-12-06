using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class AuctionBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    private async Task RemovePreconditionTrade(DomainGraph g)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        await db.TransferContracts.Where(x => x.Id == g.ContractId).ExecuteDeleteAsync(); await db.SimTransfers.Where(x => x.Id == g.TransferId).ExecuteDeleteAsync(); await db.TradeTransactions.Where(x => x.Id == g.TradeId).ExecuteDeleteAsync();
    }
    private async Task<Guid> Participant(DomainGraph g, ParticipantStatus status = ParticipantStatus.DEPOSIT_PAID, decimal depositAmount = 100000)
    {
        await DomainGraph.Fund(host, "buyer");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var wallet = await db.Wallets.SingleAsync(x => x.UserAccountId == host.Users["buyer"]);
        var p = new AuctionParticipant { Id = Guid.NewGuid(), AuctionId = g.AuctionId, UserAccountId = host.Users["buyer"], Status = status, JoinedAt = DateTime.UtcNow };
        var d = new AuctionDeposit { Id = Guid.NewGuid(), ParticipantId = p.Id, DepositCode = Guid.NewGuid().ToString("N"), DepositAmount = depositAmount, DepositStatus = DepositStatus.LOCKED };
        var journal = await scope.ServiceProvider.GetRequiredService<ILedgerService>().PostAuctionDepositLockAsync(wallet.Id, depositAmount, d.Id);
        var tx = new AuctionTransaction { Id = Guid.NewGuid(), AuctionId = g.AuctionId, WalletId = wallet.Id, AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK, TransactionStatus = TransactionStatus.COMPLETED, Amount = depositAmount, LedgerJournalId = journal.Id, JournalCode = journal.JournalCode };
        d.AuctionTransaction = tx; p.Deposits.Add(d); db.AuctionParticipants.Add(p); await db.SaveChangesAsync(); return p.Id;
    }

    [Fact]
    public async Task CreateRegisterBidAndCancel_RealLedgerAndRedis()
    {
        await DomainGraph.EnableSigning(host, "seller"); await DomainGraph.EnableSigning(host, "buyer"); await DomainGraph.Fund(host, "seller"); await DomainGraph.Fund(host, "buyer");
        var fixture = await DomainGraph.Create(host); await RemovePreconditionTrade(fixture);
        using (var scope = host.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); await db.Auctions.Where(x => x.Id == fixture.AuctionId).ExecuteDeleteAsync();
            await db.SimNumbers.Where(x => x.Id == fixture.SimId).ExecuteUpdateAsync(s => s.SetProperty(x => x.SimStatus, SimStatus.AVAILABLE)); }
        using var seller = await host.Login("seller"); using var buyer = await host.Login("buyer"); using var admin = await host.Login("admin");
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Auctions", new { simNumberId = fixture.SimId, startingPrice = -1 }), "POST /api/Auctions", "invalidBusiness", 400);
        var now = DateTime.UtcNow;
        var created = await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Auctions", new { simNumberId = fixture.SimId, auctionType = "ENGLISH", startingPrice = 1000000, reservePrice = 500000, registrationStartAt = now.AddMinutes(-1), registrationEndAt = now.AddMinutes(10), startAt = now.AddMinutes(15), endAt = now.AddHours(1), depositAmount = 100000, minimumBidIncrement = 100000, authorId = host.Users["outsider"] }), "POST /api/Auctions", "validBusiness|ownership", 200, b => { Assert.Equal(host.Users["seller"], b.GetProperty("data").GetProperty("authorId").GetGuid()); return Task.CompletedTask; });
        var id = created.GetProperty("id").GetGuid();
        await BusinessCase.Check(await seller.PostAsync($"/api/Auctions/{id}/register", null), "POST /api/Auctions/{id}/register", "ownership", 400);
        await BusinessCase.Check(await buyer.PostAsync($"/api/Auctions/{id}/register", null), "POST /api/Auctions/{id}/register", "validBusiness", 200);
        using (var scope = host.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); await db.Auctions.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.AuctionStatus, AuctionStatus.ACTIVE).SetProperty(x => x.StartAt, now.AddMinutes(-1)).SetProperty(x => x.RegistrationEndAt, now.AddMinutes(-2))); }
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Auctions/{id}/bids", new { bidAmount = -1 }), "POST /api/Auctions/{id}/bids", "invalidBusiness", 400);
        using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await outsider.PostAsJsonAsync($"/api/Auctions/{id}/bids", new { bidAmount = 1100000 }), "POST /api/Auctions/{id}/bids", "ownership", 400);
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Auctions/{id}/bids", new { bidAmount = 1100000 }), "POST /api/Auctions/{id}/bids", "validBusiness", 200, b => { Assert.Equal(1100000, b.GetProperty("data").GetProperty("bidAmount").GetDecimal()); return Task.CompletedTask; });
        await BusinessCase.Check(await buyer.GetAsync($"/api/Auctions/{id}"), "GET /api/Auctions/{id}", "validBusiness", 200);
        await BusinessCase.Check(await buyer.GetAsync($"/api/Auctions/{id}/bids"), "GET /api/Auctions/{id}/bids", "validBusiness", 200);
        await BusinessCase.Check(await admin.PatchAsync($"/api/Auctions/{id}/cancel?reason=Isolated-test-cancellation", null), "PATCH /api/Auctions/{id}/cancel", "validBusiness", 200);
        await BusinessCase.Check(await admin.PatchAsync($"/api/Auctions/{Guid.NewGuid()}/cancel?reason=Test-missing-auction", null), "PATCH /api/Auctions/{id}/cancel", "invalidBusiness", 404);
    }

    [Theory]
    [InlineData("dutch-buy")]
    [InlineData("confirm-payment")]
    [InlineData("forfeit-purchase")]
    [InlineData("runner-up/accept")]
    [InlineData("runner-up/reject")]
    [InlineData("runner-up/seller-decision")]
    public async Task FinancialTransitions_ValidStateAndWrongActor(string action)
    {
        await DomainGraph.EnableSigning(host, "buyer"); await DomainGraph.EnableSigning(host, "seller");
        var g = await DomainGraph.Create(host, type: action == "dutch-buy" ? AuctionType.DUTCH : AuctionType.ENGLISH); await RemovePreconditionTrade(g);
        var status = action.StartsWith("runner-up") ? ParticipantStatus.RUNNER_UP : action == "dutch-buy" ? ParticipantStatus.DEPOSIT_PAID : ParticipantStatus.WON;
        var p = await Participant(g, status, action is "dutch-buy" or "confirm-payment" ? 1000000 : 100000);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); var auction = await db.Auctions.SingleAsync(x => x.Id == g.AuctionId);
            if (action == "dutch-buy") { auction.StartAt = DateTime.UtcNow.AddHours(-1); auction.ReservePrice = 500000; auction.CurrentPrice = 500000; }
            else {
                auction.AuctionStatus = AuctionStatus.END;
                db.AuctionResults.Add(new AuctionResult { Id = Guid.NewGuid(), AuctionId = g.AuctionId, WinnerId = p, RunnerUpParticipantId = p, FinalPrice = 500000, RunnerUpFinalPrice = 500000, IsRunnerUpOffered = true,
                    AuctionResultStatus = action == "runner-up/seller-decision" ? AuctionResultStatus.PENDING_SELLER_CONFIRMATION : action.StartsWith("runner-up") ? AuctionResultStatus.RUNNER_UP_PENDING : AuctionResultStatus.PENDING_PAYMENT,
                    PaymentDeadline = DateTime.UtcNow.AddDays(1), RunnerUpPaymentDeadline = DateTime.UtcNow.AddDays(1) });
            }
            await db.SaveChangesAsync();
        }
        using var actor = await host.Login(action == "runner-up/seller-decision" ? "seller" : "buyer"); using var outsider = await host.Login("outsider");
        var payload = new { isApproved = true, reason = "Isolated winner withdrawal", rejectionReason = "Synthetic reason" };
        var expectedWrong = action == "dutch-buy" ? 400 : 403;
        await BusinessCase.Check(await outsider.PostAsJsonAsync($"/api/Auctions/{g.AuctionId}/{action}", payload), "POST /api/Auctions/{id}/" + action, "ownership", expectedWrong);
        await BusinessCase.Check(await actor.PostAsJsonAsync($"/api/Auctions/{g.AuctionId}/{action}", payload), "POST /api/Auctions/{id}/" + action, "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
            if (action is "dutch-buy" or "confirm-payment") Assert.Equal(500000, (await db.Escrows.SingleAsync(x => x.TradeTransaction!.AuctionId == g.AuctionId)).EscrowAmount);
            foreach (var journal in (await db.LedgerEntries.AsNoTracking().ToListAsync()).GroupBy(x => x.JournalId)) Assert.Equal(journal.Where(x => x.EntryType == LedgerEntryType.DEBIT).Sum(x => x.Amount), journal.Where(x => x.EntryType == LedgerEntryType.CREDIT).Sum(x => x.Amount)); });
    }
}
