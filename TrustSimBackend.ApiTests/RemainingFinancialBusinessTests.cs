using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class RemainingFinancialBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task ProfitWithdrawal_RealJournalAndInsufficientFunds()
    {
        using var admin = await host.Login("admin"); using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        await scope.ServiceProvider.GetRequiredService<ILedgerService>().PostJournalAsync(LedgerTransactionType.ADMIN_ADJUSTMENT, "Synthetic platform income precondition", [new(FinancialAccountType.EXTERNAL_GATEWAY_CLEARING, LedgerEntryType.DEBIT, 1000000), new(FinancialAccountType.PLATFORM_FEE_REVENUE, LedgerEntryType.CREDIT, 1000000)]); await db.SaveChangesAsync();
        object Payload(decimal amount) => new { amount, destinationBankCode = "VCB", destinationBankName = "Test Bank", destinationAccountNumber = "0000001234", destinationAccountHolderName = "TEST ADMIN", idempotencyKey = Guid.NewGuid().ToString("N") };
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Wallets/admin/financial/withdraw-profit", Payload(2000000)), "POST /api/Wallets/admin/financial/withdraw-profit", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Wallets/admin/financial/withdraw-profit", Payload(100000)), "POST /api/Wallets/admin/financial/withdraw-profit", "validBusiness", 200, async _ => Assert.True(await db.LedgerJournals.AnyAsync(x => x.TransactionType == LedgerTransactionType.ADMIN_PROFIT_WITHDRAW)));
    }

    [Fact]
    public async Task TamperSimulation_MustDetectTamperAndRestoreOriginalChain()
    {
        await DomainGraph.Fund(host, "buyer", 100000); using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Wallets/admin/ledger/simulate-tamper-test", new { sequenceNumber = 1, tamperedAmount = 777777 }), "POST /api/Wallets/admin/ledger/simulate-tamper-test", "validBusiness", 200, b => { Assert.Contains("RED", b.GetProperty("data").GetProperty("detectionStatus").GetString()); return Task.CompletedTask; });
        await BusinessCase.Check(await admin.PostAsync("/api/Wallets/admin/ledger/verify-chain", null), "POST /api/Wallets/admin/ledger/verify-chain", "validBusiness", 200, b => { Assert.True(b.GetProperty("data").GetProperty("isChainValid").GetBoolean()); return Task.CompletedTask; });
    }

    [Fact]
    public async Task ConfirmTransfer_ReleasesEscrowOnce_AndRejectsOutsider()
    {
        var graph = await DomainGraph.Create(host); await graph.HoldEscrow(host);
        using var buyer = await host.Login("buyer"); using var seller = await host.Login("seller");
        await BusinessCase.Check(await seller.PostAsync($"/api/SimTransfers/{graph.TradeId}/confirm", null), "POST /api/SimTransfers/{tradeId}/confirm", "ownership", 403);
        await BusinessCase.Check(await buyer.PostAsync($"/api/SimTransfers/{graph.TradeId}/confirm", null), "POST /api/SimTransfers/{tradeId}/confirm", "invalidBusiness", 400);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        foreach (var (type, actor) in new[] { (TransferProofType.SELLER_HANDOVER, "seller"), (TransferProofType.BUYER_RECEIPT, "buyer") })
            db.TransferProofs.Add(new TransferProof { Id = Guid.NewGuid(), AuctionId = graph.AuctionId, SimTransferId = graph.TransferId, SubmittedByUserId = host.Users[actor], ProofType = type, ProofStatus = ProofStatus.APPROVED, Version = 1 });
        await db.SaveChangesAsync();
        await BusinessCase.Check(await buyer.PostAsync($"/api/SimTransfers/{graph.TradeId}/confirm", null), "POST /api/SimTransfers/{tradeId}/confirm", "validBusiness", 200, async _ => {
            Assert.Equal(EscrowStatus.RELEASED, (await db.Escrows.AsNoTracking().SingleAsync(x => x.TradeTransactionId == graph.TradeId)).EscrowStatus);
            Assert.Equal(TradeTransactionStatus.Completed, (await db.TradeTransactions.AsNoTracking().SingleAsync(x => x.Id == graph.TradeId)).TradeTransactionStatus);
            Assert.True(await db.SimOwnerships.AnyAsync(x => x.SimNumberId == graph.SimId && x.UserAccountId == host.Users["buyer"] && x.OwnershipStatus == OwnershipStatus.ACTIVE)); });
    }
}
