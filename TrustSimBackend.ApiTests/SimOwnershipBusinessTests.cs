using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class SimOwnershipBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task Ownership_RealOtpValidation_ProviderBoundaryAndPersistedOwner()
    {
        using var seller = await host.Login("seller"); using var outsider = await host.Login("outsider");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var prefix = new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "095", SimCarrier = new SimCarrier { Id = Guid.NewGuid(), CarrierCode = "VTT", CarrierName = "Viettel" } };
        db.PhonePrefixes.Add(prefix); var profile = await db.UserProfiles.SingleAsync(x => x.UserAccountId == host.Users["seller"]); profile.VerificationStatus = VerificationStatus.VERIFIED; profile.IdentityNumber = "123456789012"; await db.SaveChangesAsync();
        const string phone = "0951234567";
        await BusinessCase.Check(await outsider.PostAsJsonAsync("/api/Sims/ownership-verification/send-otp", new { phoneNumber = phone }), "POST /api/Sims/ownership-verification/send-otp", "invalidBusiness", 403);
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Sims/ownership-verification/send-otp", new { phoneNumber = phone }), "POST /api/Sims/ownership-verification/send-otp", "validBusiness", 200);
        var otp = host.SmsCodes.Values.Single();
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Sims/ownership-verification/verify", new { phoneNumber = phone, otpCode = "wrong" }), "POST /api/Sims/ownership-verification/verify", "invalidBusiness", 400);
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/Sims/ownership-verification/verify", new { phoneNumber = phone, otpCode = otp }), "POST /api/Sims/ownership-verification/verify", "validBusiness", 200, async _ => {
            Assert.True(await db.SimOwnerships.AnyAsync(x => x.UserAccountId == host.Users["seller"] && x.SimNumber!.PhoneNumber == phone && x.OwnershipStatus == OwnershipStatus.ACTIVE)); });
        await BusinessCase.Check(await outsider.GetAsync("/api/Sims/my-ownerships"), "GET /api/Sims/my-ownerships", "ownership", 200, b => { Assert.DoesNotContain(phone, b.GetRawText()); return Task.CompletedTask; });
        await db.UserProfiles.Where(x => x.UserAccountId == host.Users["outsider"]).ExecuteUpdateAsync(s => s.SetProperty(x => x.VerificationStatus, VerificationStatus.VERIFIED));
        await BusinessCase.Check(await outsider.PostAsJsonAsync("/api/Sims/ownership-verification/send-otp", new { phoneNumber = phone }), "POST /api/Sims/ownership-verification/send-otp", "ownership", 409);
        await BusinessCase.Check(await outsider.PostAsJsonAsync("/api/Sims/ownership-verification/verify", new { phoneNumber = phone, otpCode = otp }), "POST /api/Sims/ownership-verification/verify", "ownership", 409);
    }

    [Fact]
    public async Task RegisterSim_ValidAndDuplicate_PreservesClaimedActor()
    {
        using var buyer = await host.Login("buyer"); var graph = await DomainGraph.Create(host);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var prefixId = await db.SimNumbers.Where(x => x.Id == graph.SimId).Select(x => x.PhonePrefixId).SingleAsync();
        var rhythm = new FormatRhythm { Id = Guid.NewGuid(), FormatRhythmName = "Test registration rhythm", Value = "3.3.4", Description = "Synthetic" }; db.FormatRhythms.Add(rhythm); await db.SaveChangesAsync();
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Sims/register", new { phoneNumber = "bad", formatRhythmId = rhythm.Id }), "POST /api/Sims/register", "invalidBusiness", 400);
        var phone = "095" + Random.Shared.Next(1000000, 9999999); var payload = new { phoneNumber = phone, formatRhythmId = rhythm.Id, phonePrefixId = prefixId, userAccountId = host.Users["outsider"] };
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Sims/register", payload), "POST /api/Sims/register", "validBusiness|ownership", 200, async _ => Assert.True(await db.SimOwnerships.AnyAsync(x => x.UserAccountId == host.Users["buyer"] && x.SimNumber!.PhoneNumber == phone)));
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Sims/register", payload), "POST /api/Sims/register", "invalidBusiness", 400);
    }
}
