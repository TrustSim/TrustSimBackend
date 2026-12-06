using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class HttpConcurrencyTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task ConcurrentPartySignatures_MustSignTheSameSnapshotHash()
    {
        await DomainGraph.EnableSigning(host, "buyer"); await DomainGraph.EnableSigning(host, "seller"); var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature);
        using var buyer = await host.Login("buyer"); using var seller = await host.Login("seller");
        host.SnapshotGate.Enabled = true;
        try
        {
            var payload = new { pin = SignatureBusinessTests.Pin, strokes = SignatureBusinessTests.Strokes };
            var responses = await Task.WhenAll(buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/inapp-sign", payload), seller.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/inapp-sign", payload));
            foreach (var response in responses) Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); var signatures = await db.DigitalSignatures.AsNoTracking().Where(x => x.TransferContractId == graph.ContractId).ToListAsync();
            Assert.Equal(2, signatures.Count);
            var hashes = signatures.Select(s => JsonSerializer.Deserialize<JsonElement>(s.AuditMetadataJson!).GetProperty("SignedDocumentHash").GetString()).Distinct().ToArray();
            Assert.True(hashes.Length == 1, "SIGN-RACE: buyer and seller cryptographically signed different PDF snapshots.");
            Assert.Equal(TradeTransactionStatus.PendingTransfer, (await db.TradeTransactions.AsNoTracking().SingleAsync(x => x.Id == graph.TradeId)).TradeTransactionStatus);
        }
        finally { host.SnapshotGate.Enabled = false; }
    }

    [Fact]
    public async Task ConcurrentDuplicateWebhook_MustCreditExactlyOnce()
    {
        using var buyer = await host.Login("buyer"); using var gateway = host.Client(); gateway.DefaultRequestHeaders.Add("X-Api-Key", "isolated-sepay-test-key");
        var response = await buyer.PostAsJsonAsync("/api/Wallets/deposit", new { amount = 190000, idempotencyKey = Guid.NewGuid().ToString("N") }); Assert.True(response.IsSuccessStatusCode);
        var deposit = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var before = await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.AvailableBalance).SingleAsync();
        var payload = new { id = Random.Shared.NextInt64(100000, long.MaxValue), transferType = "in", transferAmount = 190000, content = deposit.GetProperty("transactionCode").GetString(), gateway = "Test Bank", accountNumber = "0000000000" };
        var results = await Task.WhenAll(gateway.PostAsJsonAsync("/api/Wallets/sepay-webhook", payload), gateway.PostAsJsonAsync("/api/Wallets/sepay-webhook", payload));
        Assert.Equal(before + 190000, await db.Wallets.Where(x => x.UserAccountId == host.Users["buyer"]).Select(x => x.AvailableBalance).SingleAsync());
        Assert.Equal(1, await db.LedgerJournals.CountAsync(x => x.IdempotencyKey == "SEPAY-" + payload.id));
        foreach (var result in results) Assert.True(result.IsSuccessStatusCode, $"DUPLICATE-WEBHOOK: credit was recorded once, but concurrent delivery returned {(int)result.StatusCode}.");
    }
}
