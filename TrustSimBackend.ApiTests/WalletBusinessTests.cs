using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class WalletBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    private async Task<Guid> Fund(string user, decimal amount)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var wallet = await db.Wallets.SingleAsync(x => x.UserAccountId == host.Users[user]);
        await scope.ServiceProvider.GetRequiredService<ILedgerService>().PostDepositAsync(wallet.Id, amount, "SEED" + Guid.NewGuid().ToString("N"), null);
        await db.SaveChangesAsync(); return wallet.Id;
    }
    private static object Withdrawal(decimal amount = 50000) => new { amount, destinationBankCode = "VCB", destinationBankName = "Test bank", destinationAccountNumber = "0000001234", destinationAccountHolderName = "TEST USER", idempotencyKey = Guid.NewGuid().ToString("N") };

    [Fact]
    public async Task Deposit_Webhook_UpdatesBalanceExactlyOnce_AndTransactionOwner()
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider"); using var admin = await host.Login("admin"); using var gateway = host.Client();
        gateway.DefaultRequestHeaders.Add("X-Api-Key", "isolated-sepay-test-key");
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Wallets/deposit", new { amount = -1 }), "POST /api/Wallets/deposit", "invalidBusiness", 400);
        var key = Guid.NewGuid().ToString("N"); var payload = new { amount = 170000, idempotencyKey = key };
        var deposit = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Wallets/deposit", payload), "POST /api/Wallets/deposit", "validBusiness", 200);
        var id = deposit.GetProperty("transactionId").GetGuid(); var code = deposit.GetProperty("transactionCode").GetString();
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Wallets/deposit", payload), "POST /api/Wallets/deposit", "replay", 200, b => { Assert.Equal(id, b.GetProperty("data").GetProperty("transactionId").GetGuid()); return Task.CompletedTask; });
        await BusinessCase.Check(await outsider.GetAsync($"/api/Wallets/transactions/{id}"), "GET /api/Wallets/transactions/{id}", "ownership", 403);
        await BusinessCase.Check(await buyer.GetAsync($"/api/Wallets/transactions/{id}"), "GET /api/Wallets/transactions/{id}", "validBusiness", 200);
        await BusinessCase.Check(await buyer.GetAsync($"/api/Wallets/transactions/{Guid.NewGuid()}"), "GET /api/Wallets/transactions/{id}", "invalidBusiness", 404);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var before = await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.AvailableBalance).SingleAsync();
        var webhook = new { id = Random.Shared.NextInt64(100000, long.MaxValue), transferType = "in", transferAmount = 170000, content = code, gateway = "Test Bank", accountNumber = "0000000000" };
        await BusinessCase.Check(await gateway.PostAsJsonAsync("/api/Wallets/sepay-webhook", webhook), "POST /api/Wallets/sepay-webhook", "validBusiness", 200, async _ => {
            Assert.Equal(before + 170000, await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.AvailableBalance).SingleAsync()); });
        await BusinessCase.Check(await gateway.PostAsJsonAsync("/api/Wallets/sepay-webhook", webhook), "POST /api/Wallets/sepay-webhook", "replay", 200, async _ => {
            Assert.Equal(before + 170000, await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.AvailableBalance).SingleAsync()); });
        var journal = await db.LedgerJournals.OrderByDescending(x => x.CreatedDate).FirstAsync();
        await BusinessCase.Check(await admin.GetAsync($"/api/Wallets/admin/ledger/journals/{journal.Id}"), "GET /api/Wallets/admin/ledger/journals/{id}", "validBusiness", 200);
        await BusinessCase.Check(await admin.GetAsync($"/api/Wallets/admin/ledger/journals/{Guid.NewGuid()}"), "GET /api/Wallets/admin/ledger/journals/{id}", "invalidBusiness", 404);
        await BusinessCase.Check(await admin.PostAsync("/api/Wallets/admin/ledger/verify-chain", null), "POST /api/Wallets/admin/ledger/verify-chain", "validBusiness", 200, b => { Assert.True(b.GetProperty("data").GetProperty("isChainValid").GetBoolean()); Assert.True(b.GetProperty("data").GetProperty("isSignatureValid").GetBoolean()); return Task.CompletedTask; });
        foreach (var group in (await db.LedgerEntries.AsNoTracking().ToListAsync()).GroupBy(x => x.JournalId))
            Assert.Equal(group.Where(x => x.EntryType == LedgerEntryType.DEBIT).Sum(x => x.Amount), group.Where(x => x.EntryType == LedgerEntryType.CREDIT).Sum(x => x.Amount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Webhook_MissingOrWrongSecretMustNotCredit(bool wrongSecret)
    {
        using var client = host.Client(); if (wrongSecret) client.DefaultRequestHeaders.Add("X-Api-Key", "wrong-key");
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Wallets/sepay-webhook", new { id = 887733, transferType = "in", transferAmount = 100000, content = "TSUNKNOWN123" }), "POST /api/Wallets/sepay-webhook", "invalidBusiness", 401);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnauthenticatedWebhook_ValidPendingDepositMustKeepWalletUnchanged(bool wrongSecret)
    {
        using var buyer = await host.Login("buyer"); using var gateway = host.Client();
        if (wrongSecret) gateway.DefaultRequestHeaders.Add("X-Api-Key", "wrong-key");
        var pending = await buyer.PostAsJsonAsync("/api/Wallets/deposit", new { amount = 130000, idempotencyKey = Guid.NewGuid().ToString("N") });
        Assert.Equal(System.Net.HttpStatusCode.OK, pending.StatusCode);
        var code = (await pending.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("data").GetProperty("transactionCode").GetString();
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var before = await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.AvailableBalance).SingleAsync();
        var result = await gateway.PostAsJsonAsync("/api/Wallets/sepay-webhook", new { id = Random.Shared.NextInt64(100000, long.MaxValue), transferType = "in", transferAmount = 130000, content = code, gateway = "Test bank", accountNumber = "0000000000" });
        var after = await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.AvailableBalance).SingleAsync();
        Assert.True(result.StatusCode == System.Net.HttpStatusCode.Unauthorized && after == before,
            $"UNAUTHENTICATED-CREDIT: expected HTTP 401 and unchanged balance; actual HTTP {(int)result.StatusCode}, wallet delta={after - before}.");
    }

    [Theory]
    [InlineData("deposit")]
    [InlineData("deposit-intent")]
    public async Task DepositKey_CannotBeReusedByOtherAccount(string action)
    {
        using var buyer = await host.Login("buyer"); using var seller = await host.Login("seller");
        var key = Guid.NewGuid().ToString("N"); var payload = new { amount = 150000, idempotencyKey = key };
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Wallets/" + action, payload), "POST /api/Wallets/" + action, "validBusiness", 200);
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Wallets/" + action, payload), "POST /api/Wallets/" + action, "ownership", 409);
    }

    [Fact]
    public async Task Withdraw_ValidReplayAndInsufficientFrozenBalance()
    {
        await Fund("seller", 250000); using var seller = await host.Login("seller"); using var admin = await host.Login("admin");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var wallet = await db.Wallets.AsNoTracking().SingleAsync(x => x.UserAccountId == host.Users["seller"]); var before = wallet.AvailableBalance;
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Wallets/withdraw", Withdrawal(1)), "POST /api/Wallets/withdraw", "invalidBusiness", 400);
        var request = Withdrawal();
        var tx = await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Wallets/withdraw", request), "POST /api/Wallets/withdraw", "validBusiness", 200, async _ => {
            var after = await db.Wallets.AsNoTracking().SingleAsync(x => x.Id == wallet.Id); Assert.Equal(before - 50000, after.AvailableBalance); Assert.Equal(0, after.LockedBalance); });
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Wallets/withdraw", request), "POST /api/Wallets/withdraw", "replay", 200, async _ => Assert.Equal(before - 50000, await db.Wallets.Where(x => x.Id == wallet.Id).Select(x => x.AvailableBalance).SingleAsync()));
        await BusinessCase.Check(await admin.PatchAsJsonAsync($"/api/Wallets/admin/{wallet.Id}/freeze", new { freeze = true }), "PATCH /api/Wallets/admin/{id}/freeze", "validBusiness", 200);
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Wallets/withdraw", Withdrawal()), "POST /api/Wallets/withdraw", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PatchAsJsonAsync($"/api/Wallets/admin/{wallet.Id}/freeze", new { freeze = false }), "PATCH /api/Wallets/admin/{id}/freeze", "validBusiness", 200);
        await BusinessCase.Check(await admin.PatchAsJsonAsync($"/api/Wallets/admin/{Guid.NewGuid()}/freeze", new { freeze = true }), "PATCH /api/Wallets/admin/{id}/freeze", "invalidBusiness", 404);
    }

    [Theory]
    [InlineData("phase2a-success")]
    [InlineData("phase2b-failed")]
    [InlineData("simulate-callback")]
    public async Task MockPayout_PhaseOneAndTerminalCallbackAreAtomic(string action)
    {
        await Fund("consultant", 200000); using var user = await host.Login("consultant"); using var admin = await host.Login("admin");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var before = await db.Wallets.AsNoTracking().SingleAsync(x => x.UserAccountId == host.Users["consultant"]);
        var created = await BusinessCase.Check(await user.PostAsJsonAsync("/api/MockBankPayout/phase1-request", Withdrawal()), "POST /api/MockBankPayout/phase1-request", "validBusiness", 200);
        var code = created.GetProperty("transactionCode").GetString(); var callback = new { transactionCode = code, externalBankRef = "SYNTHETIC", failureReason = "Injected bank refusal", isSuccess = true };
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/MockBankPayout/" + action, callback), "POST /api/MockBankPayout/" + action, "validBusiness", 200, async _ => {
            var after = await db.Wallets.AsNoTracking().SingleAsync(x => x.Id == before.Id);
            Assert.Equal(before.AvailableBalance - (action == "phase2b-failed" ? 0 : 50000), after.AvailableBalance); Assert.Equal(0, after.LockedBalance); });
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/MockBankPayout/" + action, new { transactionCode = "UNKNOWN", failureReason = "Test", externalBankRef = "Test", isSuccess = true }), "POST /api/MockBankPayout/" + action, "invalidBusiness", 404);
    }

    [Fact]
    public async Task ManualAdjustment_MustCreateBalancedLedgerEvidence()
    {
        using var admin = await host.Login("admin"); using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var wallet = await db.Wallets.AsNoTracking().SingleAsync(x => x.UserAccountId == host.Users["outsider"]); var journals = await db.LedgerJournals.CountAsync();
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/Wallets/admin/{wallet.Id}/adjust-balance", new { amount = -1000000, reason = "Test insufficient adjustment" }), "POST /api/Wallets/admin/{id}/adjust-balance", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/Wallets/admin/{wallet.Id}/adjust-balance", new { amount = 100000, reason = "Test adjustment audit" }), "POST /api/Wallets/admin/{id}/adjust-balance", "validBusiness", 200, async _ => {
            Assert.Equal(wallet.AvailableBalance + 100000, await db.Wallets.Where(x => x.Id == wallet.Id).Select(x => x.AvailableBalance).SingleAsync());
            Assert.True(await db.LedgerJournals.CountAsync() > journals, "FIN-ADJUST: balance adjustment created no ledger journal."); });
    }
}
