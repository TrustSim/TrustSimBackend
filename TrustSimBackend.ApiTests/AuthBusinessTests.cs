using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class AuthBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task Registration_RealOtpWrongCodeThenValid_RejectsDuplicateAndReplay()
    {
        using var client = host.Client(); var name = "reg" + Guid.NewGuid().ToString("N")[..10]; var email = name + "@apitests.invalid";
        var payload = new { userName = name, email, password = ApiHost.Password };
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/register", new { userName = "", email = "bad", password = "x" }), "POST /api/Auth/register", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/register", payload), "POST /api/Auth/register", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.False(await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().UserAccounts.AnyAsync(x => x.Email == email)); });
        var otp = host.Mail.ReadOtp(email);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/verify-email", new { email, otpCode = "wrong" }), "POST /api/Auth/verify-email", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/verify-email", new { email, otpCode = otp }), "POST /api/Auth/verify-email", "validBusiness", 200, async body => {
            Assert.True(body.GetProperty("data").TryGetProperty("token", out _));
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
            var user = await db.UserAccounts.SingleAsync(x => x.Email == email); Assert.True(user.EmailConfirmed); Assert.NotEqual(ApiHost.Password, user.PasswordHash); Assert.True(await db.Wallets.AnyAsync(x => x.UserAccountId == user.Id)); });
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/register", payload), "POST /api/Auth/register", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/verify-email", new { email, otpCode = otp }), "POST /api/Auth/verify-email", "replay", 400);
    }

    [Fact]
    public async Task RefreshRotation_RejectsMissingTokenAndReuse()
    {
        using var client = host.Client();
        await BusinessCase.Check(await client.PostAsync("/api/Auth/refresh-token", null), "POST /api/Auth/refresh-token", "invalidBusiness", 401);
        var login = await client.PostAsJsonAsync("/api/Auth/login", new { userNameOrEmail = "outsider", password = ApiHost.Password });
        var refreshCookie = login.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("refreshToken=")).Split(';')[0];
        Assert.Contains("httponly", login.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("refreshToken=")).ToLowerInvariant());
        client.DefaultRequestHeaders.Add("Cookie", refreshCookie);
        await BusinessCase.Check(await client.PostAsync("/api/Auth/refresh-token", null), "POST /api/Auth/refresh-token", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.True(await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().RefreshTokens.AnyAsync(x => x.UserAccountId == host.Users["outsider"] && x.IsUsed)); });
        await BusinessCase.Check(await client.PostAsync("/api/Auth/refresh-token", null), "POST /api/Auth/refresh-token", "replay", 401);
    }

    [Fact]
    public async Task ProfileUpdate_OverridesForgedUserId_ValidatesIdentity_AndChangesPassword()
    {
        using var client = await host.Login("seller");
        await BusinessCase.Check(await client.GetAsync("/api/Auth/profile"), "GET /api/Auth/profile", "validBusiness", 200, body => { Assert.Equal(host.Users["seller"], body.GetProperty("data").GetProperty("userId").GetGuid()); return Task.CompletedTask; });
        await BusinessCase.Check(await client.PutAsJsonAsync("/api/Auth/profile", new { fullName = "", phoneNumber = "x", identityNumber = "x", address = "" }), "PUT /api/Auth/profile", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PutAsJsonAsync("/api/Auth/profile", new { userId = host.Users["buyer"], fullName = "Nguyễn Test", phoneNumber = "0951234567", identityNumber = "123456789012", address = "Test residence" }), "PUT /api/Auth/profile", "ownership", 200, async _ => {
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
            Assert.Equal("Nguyễn Test", (await db.UserProfiles.SingleAsync(x => x.UserAccountId == host.Users["seller"])).FullName);
            Assert.NotEqual("Nguyễn Test", (await db.UserProfiles.SingleAsync(x => x.UserAccountId == host.Users["buyer"])).FullName); });
        await BusinessCase.Check(await client.PutAsJsonAsync("/api/Auth/profile", new { fullName = "Nguyễn Test", phoneNumber = "0951234567", identityNumber = "123456789012", address = "Test residence" }), "PUT /api/Auth/profile", "validBusiness", 200);
        var next = "Changed-test-Password456!";
        await BusinessCase.Check(await client.PutAsJsonAsync("/api/Auth/change-password", new { currentPassword = "wrong", newPassword = next, confirmNewPassword = next }), "PUT /api/Auth/change-password", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PutAsJsonAsync("/api/Auth/change-password", new { currentPassword = ApiHost.Password, newPassword = next, confirmNewPassword = next }), "PUT /api/Auth/change-password", "validBusiness", 200);
        using var anonymous = host.Client();
        await BusinessCase.Check(await anonymous.PostAsJsonAsync("/api/Auth/login", new { userNameOrEmail = "seller", password = ApiHost.Password }), "POST /api/Auth/login", "invalidBusiness", 400);
        await BusinessCase.Check(await anonymous.PostAsJsonAsync("/api/Auth/login", new { userNameOrEmail = "seller", password = next }), "POST /api/Auth/login", "validBusiness", 200);
    }

    [Fact]
    public async Task ForgotAndResetPassword_UsesRealOtp_RejectsWrongCodeAndReplay()
    {
        using var client = host.Client(); var email = "consultant@apitests.invalid";
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/forgot-password", new { email = "missing@apitests.invalid" }), "POST /api/Auth/forgot-password", "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/forgot-password", new { email }), "POST /api/Auth/forgot-password", "validBusiness", 200);
        var resetCode = host.Mail.ReadOtp(email); var password = "Reset-test-Password456!";
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/reset-password", new { email, resetCode = "wrong", newPassword = password, confirmNewPassword = password }), "POST /api/Auth/reset-password", "invalidBusiness", 400);
        var payload = new { email, resetCode, newPassword = password, confirmNewPassword = password };
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/reset-password", payload), "POST /api/Auth/reset-password", "validBusiness", 200);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Auth/reset-password", payload), "POST /api/Auth/reset-password", "replay", 400);
    }

    [Fact]
    public async Task RevokeAll_RejectsAccessTokenFromAnotherSession()
    {
        using var logout = await host.Login("outsider");
        await BusinessCase.Check(await logout.PostAsync("/api/Auth/logout", null), "POST /api/Auth/logout", "validBusiness", 200);
        await BusinessCase.Check(await logout.PostAsync("/api/Auth/logout", null), "POST /api/Auth/logout", "invalidBusiness", 401);
        using var first = await host.Login("buyer"); using var other = await host.Login("buyer");
        await BusinessCase.Check(await first.PostAsync("/api/Auth/revoke-all", null), "POST /api/Auth/revoke-all", "validBusiness", 200);
        await BusinessCase.Check(await other.GetAsync("/api/Auth/profile"), "GET /api/Auth/profile", "invalidBusiness", 401);
    }
}
