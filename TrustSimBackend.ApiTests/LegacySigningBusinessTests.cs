using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class LegacySigningBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task LegacyOtpSend_ShouldNotOfferEmailOtpAsContractSignature()
    {
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var buyer = await host.Login("buyer");
        using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await outsider.PostAsync($"/api/Contracts/{graph.TradeId}/send-otp", null), "POST /api/Contracts/{tradeId}/send-otp", "ownership", 403);
        await BusinessCase.Check(await buyer.PostAsync($"/api/Contracts/{graph.TradeId}/send-otp", null), "POST /api/Contracts/{tradeId}/send-otp", "validBusiness", 400);
    }
    [Fact]
    public async Task LegacyOtpSign_CorrectEmailCodeCannotBypassPinAndHandwrittenBaseline()
    {
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var buyer = await host.Login("buyer");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await buyer.PostAsync($"/api/Contracts/{graph.TradeId}/send-otp", null)).StatusCode);
        using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await outsider.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/sign", new { otpCode = "000000" }), "POST /api/Contracts/{tradeId}/sign", "ownership", 403);
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/sign", new { otpCode = "000000" }), "POST /api/Contracts/{tradeId}/sign", "invalidBusiness", 400);
        var otp = host.Mail.ReadOtp("buyer@apitests.invalid");
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/sign", new { otpCode = otp }), "POST /api/Contracts/{tradeId}/sign", "validBusiness", 400);
    }

    [Fact]
    public async Task SmartCaPendingLifecycle_AliasesAndWebhookMustNotRecordSignature()
    {
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider"); using var webhook = host.Client();
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var profile = await db.UserProfiles.SingleAsync(x => x.UserAccountId == host.Users["buyer"]); profile.IdentityNumber = "123456789012"; profile.VerificationStatus = VerificationStatus.VERIFIED; await db.SaveChangesAsync();
        await BusinessCase.Check(await buyer.GetAsync($"/api/Contracts/{graph.TradeId}/smartca/certificates"), "GET /api/Contracts/{tradeId}/smartca/certificates", "validBusiness", 200);
        await BusinessCase.Check(await outsider.GetAsync($"/api/Contracts/{graph.TradeId}/smartca/certificates"), "GET /api/Contracts/{tradeId}/smartca/certificates", "ownership", 403);
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/smartca/sign", new { citizenId = "999999999999" }), "POST /api/Contracts/{tradeId}/smartca/sign", "ownership", 403);
        var initiated = await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/smartca/sign", new { }), "POST /api/Contracts/{tradeId}/smartca/sign", "validBusiness", 200);
        var code = initiated.GetProperty("tranCode").GetString();
        await BusinessCase.Check(await buyer.GetAsync($"/api/Contracts/{graph.TradeId}/smartca/pending"), "GET /api/Contracts/{tradeId}/smartca/pending", "validBusiness", 200, b => { Assert.Equal(code, b.GetProperty("data").GetProperty("tranCode").GetString()); return Task.CompletedTask; });
        await BusinessCase.Check(await outsider.GetAsync($"/api/Contracts/{graph.TradeId}/smartca/pending"), "GET /api/Contracts/{tradeId}/smartca/pending", "ownership", 403);
        foreach (var (path, endpoint) in new[] {
            ($"/api/Contracts/{graph.TradeId}/smartca/sign/{code}/check", "POST /api/Contracts/{tradeId}/smartca/sign/{tranCode}/check"),
            ($"/api/Contracts/{graph.TradeId}/smartca/transactions/{code}/check-status", "POST /api/Contracts/{tradeId}/smartca/transactions/{tranCode}/check-status") })
        {
            await BusinessCase.Check(await outsider.PostAsync(path, null), endpoint, "ownership", 403);
            await BusinessCase.Check(await buyer.PostAsync(path, null), endpoint, "validBusiness", 400, async _ => Assert.False(await db.DigitalSignatures.AnyAsync(x => x.TransferContractId == graph.ContractId)));
        }
        await BusinessCase.Check(await webhook.PostAsJsonAsync("/api/Contracts/smartca/webhook", new { tran_code = code, status_code = 200, sp_id = "ISOLATED-TEST-SP" }), "POST /api/Contracts/smartca/webhook", "validBusiness", 400, async _ => Assert.False(await db.DigitalSignatures.AnyAsync(x => x.TransferContractId == graph.ContractId)));
        await BusinessCase.Check(await webhook.PostAsJsonAsync("/api/Contracts/smartca/webhook", new { tran_code = code, status_code = 200, sp_id = "ATTACKER" }), "POST /api/Contracts/smartca/webhook", "invalidBusiness", 403);
    }

    [Fact]
    public async Task Integrity_UnsignedContractCannotBeDeclaredValidByClientHash()
    {
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var buyer = await host.Login("buyer");
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/verify-integrity", new { clientSha256 = new string('a', 64) }), "POST /api/Contracts/{tradeId}/verify-integrity", "validBusiness", 200, b => { Assert.False(b.GetProperty("data").GetProperty("isValid").GetBoolean()); return Task.CompletedTask; });
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{Guid.NewGuid()}/verify-integrity", new { clientSha256 = new string('a', 64) }), "POST /api/Contracts/{tradeId}/verify-integrity", "invalidBusiness", 404);
        using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await outsider.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/verify-integrity", new { clientSha256 = new string('a', 64) }), "POST /api/Contracts/{tradeId}/verify-integrity", "ownership", 403);
    }
}
