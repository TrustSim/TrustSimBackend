using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class SignatureBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    public const string Pin = "583916";
    public static readonly object[] Strokes = [Enumerable.Range(0, 40).Select(i => new { x = i * 3d, y = Math.Sin(i / 5d) * 30 + i, t = i * 12d }).ToArray()];
    public static object CreateSignature(string name, bool active = true) => new { signatureName = name, pin = Pin, activateImmediately = active, requireHandwrittenMatch = true, baselineStrokes = Strokes };

    [Fact]
    public async Task Pin_SetupChangeVerifyAndWrongOldPin()
    {
        using var client = await host.Login("seller");
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Users/me/pin/setup", new { pin = "short" }), "POST /api/Users/me/pin/setup", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Users/me/pin/setup", new { pin = Pin }), "POST /api/Users/me/pin/setup", "validBusiness", 200);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Users/me/pin/change", new { oldPin = "000000", newPin = "592817" }), "POST /api/Users/me/pin/change", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Users/me/pin/change", new { oldPin = Pin, newPin = "592817" }), "POST /api/Users/me/pin/change", "validBusiness", 200);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Users/me/pin/verify", new { pin = Pin }), "POST /api/Users/me/pin/verify", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Users/me/pin/verify", new { pin = "592817" }), "POST /api/Users/me/pin/verify", "validBusiness", 200);
    }

    [Fact]
    public async Task SignatureLifecycle_RealKeyAndBaseline_ActiveUniquenessAndOwnership()
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await buyer.PostAsJsonAsync("/api/Users/me/pin/setup", new { pin = Pin })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await outsider.PostAsJsonAsync("/api/Users/me/pin/setup", new { pin = Pin })).StatusCode);
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Users/me/signatures", new { signatureName = "Missing baseline", pin = Pin }), "POST /api/Users/me/signatures", "invalidBusiness", 400);
        var first = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Users/me/signatures", CreateSignature("First")), "POST /api/Users/me/signatures", "validBusiness", 200,
            b => { Assert.Contains("BEGIN PUBLIC KEY", b.GetProperty("data").GetProperty("publicKey").GetString()); Assert.True(b.GetProperty("data").GetProperty("hasBaselineSignature").GetBoolean()); return Task.CompletedTask; });
        var firstId = first.GetProperty("id").GetGuid();
        var second = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Users/me/signatures", CreateSignature("Second", false)), "POST /api/Users/me/signatures", "validBusiness", 200);
        var secondId = second.GetProperty("id").GetGuid();
        foreach (var verb in new[] { "PUT", "DELETE", "ACTIVATE" })
        {
            var path = $"/api/Users/me/signatures/{secondId}";
            var response = verb == "PUT" ? await outsider.PutAsJsonAsync(path, new { pin = Pin, signatureName = "Forged" }) : verb == "ACTIVATE" ? await outsider.PostAsJsonAsync(path + "/activate", new { pin = Pin }) : await outsider.SendAsync(new(HttpMethod.Delete, path) { Content = JsonContent.Create(new { pin = Pin }) });
            await BusinessCase.Check(response, (verb == "ACTIVATE" ? "POST" : verb) + " /api/Users/me/signatures/{signatureId}" + (verb == "ACTIVATE" ? "/activate" : ""), "ownership", 404);
        }
        await BusinessCase.Check(await buyer.PutAsJsonAsync($"/api/Users/me/signatures/{secondId}", new { signatureName = "Renamed", pin = "000000" }), "PUT /api/Users/me/signatures/{signatureId}", "invalidBusiness", 400);
        await BusinessCase.Check(await buyer.PutAsJsonAsync($"/api/Users/me/signatures/{secondId}", new { signatureName = "Renamed", pin = Pin }), "PUT /api/Users/me/signatures/{signatureId}", "validBusiness", 200);
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Users/me/signatures/{secondId}/activate", new { pin = Pin }), "POST /api/Users/me/signatures/{signatureId}/activate", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().UserSecurityProfiles.CountAsync(x => x.UserAccountId == host.Users["buyer"] && x.IsActive)); });
        await BusinessCase.Check(await buyer.GetAsync("/api/Users/me/signing-eligibility"), "GET /api/Users/me/signing-eligibility", "validBusiness", 200, b => { Assert.True(b.GetProperty("data").GetProperty("canParticipateInAuction").GetBoolean()); return Task.CompletedTask; });
        await BusinessCase.Check(await outsider.GetAsync("/api/Users/me/signatures"), "GET /api/Users/me/signatures", "ownership", 200, b => { Assert.DoesNotContain(firstId.ToString(), b.GetRawText()); return Task.CompletedTask; });
        await BusinessCase.Check(await buyer.SendAsync(new(HttpMethod.Delete, $"/api/Users/me/signatures/{firstId}") { Content = JsonContent.Create(new { pin = Pin }) }), "DELETE /api/Users/me/signatures/{signatureId}", "validBusiness", 200);
        await BusinessCase.Check(await buyer.SendAsync(new(HttpMethod.Delete, $"/api/Users/me/signatures/{Guid.NewGuid()}") { Content = JsonContent.Create(new { pin = Pin }) }), "DELETE /api/Users/me/signatures/{signatureId}", "invalidBusiness", 404);
    }
}
