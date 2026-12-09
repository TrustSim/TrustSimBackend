using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class AlertBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task AlertCrud_ValidInvalidVersionAndOwnership()
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/AuctionAlerts", new { name = "Missing filters" }), "POST /api/AuctionAlerts", "invalidBusiness", 400);
        var created = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/AuctionAlerts", new { name = "Test alert", auctionType = "ENGLISH", minPrice = 10000, maxPrice = 1000000, userId = host.Users["outsider"] }), "POST /api/AuctionAlerts", "validBusiness|ownership", 200, b => { Assert.Equal(host.Users["buyer"], b.GetProperty("data").GetProperty("userId").GetGuid()); return Task.CompletedTask; }); var id = created.GetProperty("id").GetGuid();
        await BusinessCase.Check(await outsider.PutAsJsonAsync($"/api/AuctionAlerts/{id}", new { name = "Forged", auctionType = "DUTCH", expectedVersion = 1 }), "PUT /api/AuctionAlerts/{id}", "ownership", 404);
        await BusinessCase.Check(await buyer.PutAsJsonAsync($"/api/AuctionAlerts/{id}", new { name = "Changed", auctionType = "DUTCH", expectedVersion = 1 }), "PUT /api/AuctionAlerts/{id}", "validBusiness", 200);
        await BusinessCase.Check(await outsider.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=2"), "DELETE /api/AuctionAlerts/{id}", "ownership", 404);
        await BusinessCase.Check(await buyer.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=1"), "DELETE /api/AuctionAlerts/{id}", "invalidBusiness", 409);
        await BusinessCase.Check(await buyer.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=2"), "DELETE /api/AuctionAlerts/{id}", "validBusiness", 200);
    }
    [Fact]
    public async Task Maintenance_RetryResetsOnlyManualRecoveryEvent()
    {
        var graph = await DomainGraph.Create(host); using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var e = await db.AuctionAlertEvents.SingleAsync(x => x.AuctionId == graph.AuctionId); e.Status = "MANUAL_RECOVERY"; e.Attempts = 8; await db.SaveChangesAsync(); using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.PostAsync($"/api/AuctionAlerts/maintenance/{e.Id}/retry?delivery=false", null), "POST /api/AuctionAlerts/maintenance/{id}/retry", "validBusiness", 200, async _ => { Assert.Equal("PENDING", (await db.AuctionAlertEvents.AsNoTracking().SingleAsync(x => x.Id == e.Id)).Status); });
        await BusinessCase.Check(await admin.PostAsync($"/api/AuctionAlerts/maintenance/{Guid.NewGuid()}/retry?delivery=false", null), "POST /api/AuctionAlerts/maintenance/{id}/retry", "invalidBusiness", 404);
    }
}
