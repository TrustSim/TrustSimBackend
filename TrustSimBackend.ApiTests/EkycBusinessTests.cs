using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class EkycBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1sAAAAASUVORK5CYII=");
    public static MultipartFormDataContent Images(params string[] names)
    {
        var form = new MultipartFormDataContent();
        foreach (var name in names) { var image = new ByteArrayContent(Png); image.Headers.ContentType = new("image/png"); form.Add(image, name, "synthetic.png"); }
        return form;
    }

    [Fact]
    public async Task Ekyc_DraftReviewedFormConfirmationAndIndependentAdminApproval()
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider"); using var admin = await host.Login("admin");
        using var empty = new MultipartFormDataContent();
        await BusinessCase.Check(await buyer.PostAsync("/api/Users/kyc/submit-ekyc", empty), "POST /api/Users/kyc/submit-ekyc", "invalidBusiness", 400);
        using var form = Images("FrontCardImage", "BackCardImage", "SelfieImage");
        await BusinessCase.Check(await buyer.PostAsync("/api/Users/kyc/submit-ekyc", form), "POST /api/Users/kyc/submit-ekyc", "validBusiness", 200);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var draft = await db.IdentityVerifications.AsNoTracking().SingleAsync(x => x.UserProfile!.UserAccountId == host.Users["buyer"]);
        var raw = draft.OcrRawData;
        Assert.Null(draft.UserConfirmedAt);
        Assert.NotEqual(VerificationStatus.VERIFIED, (await db.UserProfiles.SingleAsync(x => x.UserAccountId == host.Users["buyer"])).VerificationStatus);
        var reviewed = new { fullName = "Nguyen Reviewed Test", identityNumber = "123456789012", dateOfBirth = "1990-01-01", address = "Reviewed test residence" };
        var confirm = new { verificationId = draft.Id, expectedVersion = draft.ReviewVersion, accepted = true, reviewedData = reviewed };
        await BusinessCase.Check(await outsider.PostAsJsonAsync("/api/Users/kyc/confirm-ekyc", confirm), "POST /api/Users/kyc/confirm-ekyc", "ownership", 404);
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Users/kyc/confirm-ekyc", new { verificationId = draft.Id, expectedVersion = draft.ReviewVersion, accepted = false, reviewedData = reviewed }), "POST /api/Users/kyc/confirm-ekyc", "invalidBusiness", 400);
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Users/kyc/confirm-ekyc", confirm), "POST /api/Users/kyc/confirm-ekyc", "validBusiness", 200, async _ => {
            var persisted = await db.IdentityVerifications.AsNoTracking().SingleAsync(x => x.Id == draft.Id); Assert.NotNull(persisted.UserConfirmedAt); Assert.Equal(raw, persisted.OcrRawData);
            Assert.NotEqual("Nguyen Reviewed Test", (await db.UserProfiles.AsNoTracking().SingleAsync(x => x.UserAccountId == host.Users["buyer"])).FullName); });
        await BusinessCase.Check(await buyer.GetAsync("/api/Users/kyc/status"), "GET /api/Users/kyc/status", "validBusiness", 200);
        await BusinessCase.Check(await buyer.GetAsync("/api/Users/kyc/history"), "GET /api/Users/kyc/history", "validBusiness", 200, b => { Assert.Contains(draft.Id.ToString(), b.GetRawText()); return Task.CompletedTask; });
        await BusinessCase.Check(await outsider.GetAsync("/api/Users/kyc/history"), "GET /api/Users/kyc/history", "ownership", 200, b => { Assert.DoesNotContain(draft.Id.ToString(), b.GetRawText()); return Task.CompletedTask; });
        await BusinessCase.Check(await admin.GetAsync($"/api/Users/admin/kyc/{draft.Id}"), "GET /api/Users/admin/kyc/{verificationId}", "validBusiness", 200);
        await BusinessCase.Check(await admin.GetAsync($"/api/Users/admin/kyc/{Guid.NewGuid()}"), "GET /api/Users/admin/kyc/{verificationId}", "invalidBusiness", 404);
        var current = await db.IdentityVerifications.AsNoTracking().SingleAsync(x => x.Id == draft.Id);
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/Users/admin/kyc/{draft.Id}/review", new { status = "VERIFIED", expectedVersion = draft.ReviewVersion, evidenceChecked = true }), "POST /api/Users/admin/kyc/{verificationId}/review", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/Users/admin/kyc/{draft.Id}/review", new { status = "VERIFIED", expectedVersion = current.ReviewVersion, evidenceChecked = true }), "POST /api/Users/admin/kyc/{verificationId}/review", "validBusiness", 200, async _ => {
            var profile = await db.UserProfiles.AsNoTracking().SingleAsync(x => x.UserAccountId == host.Users["buyer"]); Assert.Equal(VerificationStatus.VERIFIED, profile.VerificationStatus); Assert.Equal("Nguyen Reviewed Test", profile.FullName); });
    }

    [Fact]
    public async Task Vision_ValidImageAndInvalidExtension()
    {
        using var client = host.Client(); using var image = Images("file");
        await BusinessCase.Check(await client.PostAsync("/api/Vision/ocr/detect-text", image), "POST /api/Vision/ocr/detect-text", "validBusiness", 200, b => { Assert.Equal("Synthetic OCR text", b.GetProperty("data").GetProperty("fullText").GetString()); return Task.CompletedTask; });
        using var invalid = new MultipartFormDataContent(); invalid.Add(new ByteArrayContent(Png), "file", "script.exe");
        await BusinessCase.Check(await client.PostAsync("/api/Vision/ocr/detect-text", invalid), "POST /api/Vision/ocr/detect-text", "invalidBusiness", 400);
    }
}
