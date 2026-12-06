using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class CommunicationBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    private async Task VerifiedUsers()
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        await db.UserProfiles.ExecuteUpdateAsync(x => x.SetProperty(p => p.VerificationStatus, VerificationStatus.VERIFIED));
    }
    [Fact]
    public async Task Notifications_ReadStateAndOwnership()
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var n = new Notification { UserId = host.Users["buyer"], Title = "Private test notification", Content = "Only buyer" }; db.Notifications.Add(n); await db.SaveChangesAsync();
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await outsider.PatchAsync($"/api/Notifications/{n.Id}/read", null), "PATCH /api/Notifications/{id}/read", "ownership", 403);
        Assert.False((await db.Notifications.AsNoTracking().SingleAsync(x => x.Id == n.Id)).IsRead);
        await BusinessCase.Check(await buyer.GetAsync("/api/Notifications/unread-count"), "GET /api/Notifications/unread-count", "validBusiness", 200, b => { Assert.True(b.GetProperty("data").GetInt32() >= 1); return Task.CompletedTask; });
        await BusinessCase.Check(await buyer.PatchAsync($"/api/Notifications/{n.Id}/read", null), "PATCH /api/Notifications/{id}/read", "validBusiness", 200, async _ => Assert.True((await db.Notifications.AsNoTracking().SingleAsync(x => x.Id == n.Id)).IsRead));
        await BusinessCase.Check(await buyer.PatchAsync($"/api/Notifications/{Guid.NewGuid()}/read", null), "PATCH /api/Notifications/{id}/read", "invalidBusiness", 404);
        await BusinessCase.Check(await outsider.GetAsync("/api/Notifications"), "GET /api/Notifications", "ownership", 200, b => { Assert.DoesNotContain(n.Id.ToString(), b.GetRawText()); return Task.CompletedTask; });
    }
    [Fact]
    public async Task Broadcast_ValidPersistsAndEmptyRejected()
    {
        using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Notifications/broadcast", new { title = "", content = "" }), "POST /api/Notifications/broadcast", "invalidBusiness", 400);
        var title = "Broadcast " + Guid.NewGuid().ToString("N");
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Notifications/broadcast", new { title, content = "Test only", targetRole = "USER" }), "POST /api/Notifications/broadcast", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.Equal(3, await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().Notifications.CountAsync(x => x.Title == title)); });
    }
    [Fact]
    public async Task DirectChat_ValidMessageReadAndOutsiderDenied()
    {
        await VerifiedUsers(); using var buyer = await host.Login("buyer"); using var seller = await host.Login("seller"); using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Chat/conversations/direct", new { targetUserId = host.Users["buyer"] }), "POST /api/Chat/conversations/direct", "invalidBusiness", 400);
        var c = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Chat/conversations/direct", new { targetUserId = host.Users["seller"], initialMessage = "Xin chào" }), "POST /api/Chat/conversations/direct", "validBusiness", 200);
        var id = c.GetProperty("id").GetGuid();
        using var forgedMessage = new MultipartFormDataContent(); forgedMessage.Add(new StringContent("Outsider attempt"), "Content");
        await BusinessCase.Check(await outsider.PostAsync($"/api/Chat/conversations/{id}/messages", forgedMessage), "POST /api/Chat/conversations/{conversationId}/messages", "ownership", 403);
        await BusinessCase.Check(await outsider.GetAsync($"/api/Chat/conversations/{id}/messages"), "GET /api/Chat/conversations/{conversationId}/messages", "ownership", 403);
        await BusinessCase.Check(await buyer.GetAsync($"/api/Chat/conversations/{id}/messages"), "GET /api/Chat/conversations/{conversationId}/messages", "validBusiness", 200, b => { Assert.Contains("Xin chào", b.GetRawText()); return Task.CompletedTask; });
        using var form = new MultipartFormDataContent(); form.Add(new StringContent("Hello from seller"), "Content");
        await BusinessCase.Check(await seller.PostAsync($"/api/Chat/conversations/{id}/messages", form), "POST /api/Chat/conversations/{conversationId}/messages", "validBusiness", 200);
        using var empty = new MultipartFormDataContent();
        await BusinessCase.Check(await seller.PostAsync($"/api/Chat/conversations/{id}/messages", empty), "POST /api/Chat/conversations/{conversationId}/messages", "invalidBusiness", 400);
        await BusinessCase.Check(await outsider.PostAsync($"/api/Chat/conversations/{id}/read", null), "POST /api/Chat/conversations/{conversationId}/read", "ownership", 403);
        await BusinessCase.Check(await buyer.PostAsync($"/api/Chat/conversations/{id}/read", null), "POST /api/Chat/conversations/{conversationId}/read", "validBusiness", 200);
        await BusinessCase.Check(await buyer.GetAsync("/api/Chat/users/search?keyword=seller"), "GET /api/Chat/users/search", "validBusiness", 200, b => { Assert.Contains(host.Users["seller"].ToString(), b.GetRawText()); return Task.CompletedTask; });
    }
    [Fact]
    public async Task SupportChat_ClaimResolveAndPrivateAssignee()
    {
        await VerifiedUsers(); using var buyer = await host.Login("buyer"); using var staff = await host.Login("consultant"); using var outsider = await host.Login("outsider");
        var c = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Chat/conversations/support", new { initialMessage = "Need support" }), "POST /api/Chat/conversations/support", "validBusiness", 200);
        var id = c.GetProperty("id").GetGuid();
        await BusinessCase.Check(await staff.PostAsync($"/api/Chat/conversations/{id}/claim", null), "POST /api/Chat/conversations/{conversationId}/claim", "validBusiness", 200, b => { Assert.Equal(host.Users["consultant"].ToString(), b.GetProperty("data").GetProperty("assignedStaff").GetProperty("userId").GetString()); return Task.CompletedTask; });
        using var otherStaff = await host.Login("admin");
        await BusinessCase.Check(await otherStaff.PostAsync($"/api/Chat/conversations/{id}/claim", null), "POST /api/Chat/conversations/{conversationId}/claim", "ownership", 403);
        await BusinessCase.Check(await outsider.PostAsync($"/api/Chat/conversations/{id}/resolve", null), "POST /api/Chat/conversations/{conversationId}/resolve", "ownership", 403);
        await BusinessCase.Check(await staff.PostAsync($"/api/Chat/conversations/{id}/resolve", null), "POST /api/Chat/conversations/{conversationId}/resolve", "validBusiness", 200);
        await BusinessCase.Check(await staff.PostAsync($"/api/Chat/conversations/{Guid.NewGuid()}/claim", null), "POST /api/Chat/conversations/{conversationId}/claim", "invalidBusiness", 404);
    }

    [Fact]
    public async Task SupportChat_RejectsUnverifiedAccount()
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var profile = await db.UserProfiles.SingleAsync(x => x.UserAccountId == host.Users["outsider"]); var before = profile.VerificationStatus;
        try { profile.VerificationStatus = VerificationStatus.PENDING_VERIFICATION; await db.SaveChangesAsync(); using var client = await host.Login("outsider");
            await BusinessCase.Check(await client.PostAsJsonAsync("/api/Chat/conversations/support", new { initialMessage = "Test" }), "POST /api/Chat/conversations/support", "invalidBusiness", 403); }
        finally { profile.VerificationStatus = before; await db.SaveChangesAsync(); }
    }
}
