using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class ListIsolationBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Theory]
    [InlineData("TradeTransactions")]
    [InlineData("Sims/my-sims")]
    [InlineData("AuctionAlerts")]
    [InlineData("ai/consultant/sessions")]
    [InlineData("Chat/conversations")]
    [InlineData("Disputes")]
    [InlineData("Wallets/transactions")]
    public async Task CurrentUserList_NeverIncludesAnotherAccountsKnownRecord(string resource)
    {
        using var buyer = await host.Login("buyer"); using var seller = await host.Login("seller"); using var outsider = await host.Login("outsider");
        var owner = buyer; string marker;
        if (resource is "TradeTransactions" or "Sims/my-sims" or "Disputes")
        {
            var graph = await DomainGraph.Create(host);
            if (resource == "Sims/my-sims") { owner = seller; marker = graph.SimId.ToString(); }
            else if (resource == "TradeTransactions") marker = graph.TradeId.ToString();
            else { var created = await buyer.PostAsJsonAsync("/api/Disputes", new { tradeTransactionId = graph.TradeId, reason = "Synthetic ownership isolation evidence", category = "OTHER", createRequestId = Guid.NewGuid() }); Assert.True(created.IsSuccessStatusCode); marker = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("id").GetString()!; }
        }
        else if (resource == "AuctionAlerts")
        {
            var created = await buyer.PostAsJsonAsync("/api/AuctionAlerts", new { name = "Private list isolation", auctionType = "ENGLISH", minPrice = 10000, maxPrice = 1000000 }); Assert.True(created.IsSuccessStatusCode);
            marker = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("id").GetString()!;
        }
        else if (resource == "ai/consultant/sessions")
        {
            var created = await buyer.PostAsJsonAsync("/api/ai/consultant/chat", new { message = "Tìm SIM đầu 095" }); Assert.True(created.IsSuccessStatusCode);
            marker = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("sessionId").GetString()!;
        }
        else if (resource == "Chat/conversations")
        {
            using var scope = host.Services.CreateScope(); await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().UserProfiles.ExecuteUpdateAsync(s => s.SetProperty(x => x.VerificationStatus, VerificationStatus.VERIFIED));
            var created = await buyer.PostAsJsonAsync("/api/Chat/conversations/direct", new { targetUserId = host.Users["seller"], initialMessage = "Private conversation" }); Assert.True(created.IsSuccessStatusCode);
            marker = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("id").GetString()!;
        }
        else
        {
            var created = await buyer.PostAsJsonAsync("/api/Wallets/deposit", new { amount = 150000, idempotencyKey = Guid.NewGuid().ToString("N") }); Assert.True(created.IsSuccessStatusCode);
            marker = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("transactionId").GetString()!;
        }
        var path = "/api/" + resource;
        await BusinessCase.Check(await owner.GetAsync(path), "GET " + path, "validBusiness", 200, b => { Assert.Contains(marker, b.GetRawText()); return Task.CompletedTask; });
        await BusinessCase.Check(await outsider.GetAsync(path), "GET " + path, "ownership", 200, b => { Assert.DoesNotContain(marker, b.GetRawText()); return Task.CompletedTask; });
    }
}
