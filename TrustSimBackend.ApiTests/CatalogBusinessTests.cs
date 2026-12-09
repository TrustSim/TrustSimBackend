using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class CatalogBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Theory]
    [InlineData("Categories")]
    [InlineData("PhonePrefixes")]
    [InlineData("FormatRhythms")]
    [InlineData("Sims")]
    public async Task Crud_ValidInvalidDuplicateMissingAndSoftDelete(string resource)
    {
        using var admin = await host.Login("admin");
        var unique = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var carrier = new SimCarrier { CarrierCode = "T" + unique, CarrierName = "Test Network" };
        var prefix = new PhonePrefix { PrefixValue = "095", SimCarrier = carrier };
        var existingPrefix = await db.PhonePrefixes.FirstOrDefaultAsync(x => x.PrefixValue == "095");
        if (existingPrefix != null) prefix = existingPrefix;
        else { db.PhonePrefixes.Add(prefix); await db.SaveChangesAsync(); }
        if (resource == "PhonePrefixes" && existingPrefix != null) { db.SimCarriers.Add(carrier); await db.SaveChangesAsync(); }
        object payload = resource switch {
            "Categories" => new { categoryCode = "TEST_" + unique, categoryName = "Số thử nghiệm", description = "Synthetic", valuationMultiplier = 1.1, patternRegex = "(\\d)\\1{2}$", matchScope = "ANY_BLOCK" },
            "PhonePrefixes" => new { prefixValue = "08" + Random.Shared.Next(0, 9), simCarrierId = carrier.Id },
            "FormatRhythms" => new { formatRhythmName = "Test " + unique, value = "3.3.4", description = unique },
            _ => new { phoneNumber = "095" + Random.Shared.Next(1000000, 9999999), phonePrefixId = prefix.Id }
        };
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/{resource}", new { }), $"POST /api/{resource}", "invalidBusiness", 400);
        var created = await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/{resource}", payload), $"POST /api/{resource}", "validBusiness", 200,
            body => { Assert.NotEqual(Guid.Empty, body.GetProperty("data").GetProperty("id").GetGuid()); return Task.CompletedTask; });
        var id = created.GetProperty("id").GetGuid();
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/{resource}", payload), $"POST /api/{resource}", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.GetAsync($"/api/{resource}/{id}"), $"GET /api/{resource}/{{id}}", "validBusiness", 200,
            body => { Assert.Equal(id, body.GetProperty("data").GetProperty("id").GetGuid()); return Task.CompletedTask; });
        await BusinessCase.Check(await admin.GetAsync($"/api/{resource}/{Guid.NewGuid()}"), $"GET /api/{resource}/{{id}}", "invalidBusiness", 404);
        object update = resource switch {
            "Categories" => new { categoryName = "Changed " + unique, description = "Updated", valuationMultiplier = 1.2 },
            "PhonePrefixes" => new { prefixValue = ((dynamic)payload).prefixValue, simCarrierId = carrier.Id },
            "FormatRhythms" => new { formatRhythmName = "Changed " + unique, value = "3.3.4", description = "Updated" },
            _ => new { phonePrefixId = prefix.Id, phoneNumber = ((dynamic)payload).phoneNumber }
        };
        await BusinessCase.Check(await admin.PutAsJsonAsync($"/api/{resource}/{id}", new { }), $"PUT /api/{resource}/{{id}}", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PutAsJsonAsync($"/api/{resource}/{id}", update), $"PUT /api/{resource}/{{id}}", "validBusiness", 200);
        await BusinessCase.Check(await admin.DeleteAsync($"/api/{resource}/{id}"), $"DELETE /api/{resource}/{{id}}", "validBusiness", 200,
            async _ => { Assert.Equal(System.Net.HttpStatusCode.NotFound, (await admin.GetAsync($"/api/{resource}/{id}")).StatusCode); });
        await BusinessCase.Check(await admin.DeleteAsync($"/api/{resource}/{Guid.NewGuid()}"), $"DELETE /api/{resource}/{{id}}", "invalidBusiness", 404);
    }
}
