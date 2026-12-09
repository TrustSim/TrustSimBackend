using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class AdministrationBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task UserAdministration_CreateReadUpdateAndStatus()
    {
        using var admin = await host.Login("admin"); var name = "staff" + Guid.NewGuid().ToString("N")[..8];
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Users/admin", new { userName = "", email = "bad", password = "x" }), "POST /api/Users/admin", "invalidBusiness", 400);
        var payload = new { userName = name, email = name + "@apitests.invalid", password = ApiHost.Password, role = "CONSULTANT", fullName = "Synthetic Staff", phoneNumber = "095" + Random.Shared.Next(1000000, 9999999), identityNumber = "123456789111", dateOfBirth = "1990-01-01T00:00:00Z", address = "Test address" };
        var user = await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Users/admin", payload), "POST /api/Users/admin", "validBusiness", 200); var id = user.GetProperty("id").GetGuid();
        await BusinessCase.Check(await admin.GetAsync($"/api/Users/admin/{id}"), "GET /api/Users/admin/{id}", "validBusiness", 200, b => { Assert.Equal(name, b.GetProperty("data").GetProperty("userName").GetString()); return Task.CompletedTask; });
        await BusinessCase.Check(await admin.GetAsync($"/api/Users/admin/{Guid.NewGuid()}"), "GET /api/Users/admin/{id}", "invalidBusiness", 404);
        await BusinessCase.Check(await admin.PutAsJsonAsync($"/api/Users/admin/{id}", new { }), "PUT /api/Users/admin/{id}", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PutAsJsonAsync($"/api/Users/admin/{id}", payload), "PUT /api/Users/admin/{id}", "validBusiness", 200);
        await BusinessCase.Check(await admin.PatchAsync($"/api/Users/admin/{id}/status?isActive=false", null), "PATCH /api/Users/admin/{id}/status", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.True((await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().UserAccounts.IgnoreQueryFilters().SingleAsync(x => x.Id == id)).IsDeleted); });
        await BusinessCase.Check(await admin.PatchAsync($"/api/Users/admin/{Guid.NewGuid()}/status?isActive=false", null), "PATCH /api/Users/admin/{id}/status", "invalidBusiness", 404);
    }

    [Fact]
    public async Task AvatarUpload_PersistsUrl_RejectsEmpty()
    {
        using var buyer = await host.Login("buyer"); using var empty = new MultipartFormDataContent();
        await BusinessCase.Check(await buyer.PutAsync("/api/Auth/avatar", empty), "PUT /api/Auth/avatar", "invalidBusiness", 400);
        using var form = EkycBusinessTests.Images("File");
        await BusinessCase.Check(await buyer.PutAsync("/api/Auth/avatar", form), "PUT /api/Auth/avatar", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); var url = (await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().UserProfiles.SingleAsync(x => x.UserAccountId == host.Users["buyer"])).AvatarImg;
            Assert.True(host.Storage.Files.ContainsKey(url!)); });
    }

    [Fact]
    public async Task AuditDetail_ExistingAndMissing()
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var audit = new AuditLog { Id = Guid.NewGuid(), ActorId = host.Users["admin"], AuditLogName = "Synthetic test event", EntityId = Guid.NewGuid(), EntityName = "Test", NewData = "{}", OldData = "{}" }; db.AuditLogs.Add(audit); await db.SaveChangesAsync();
        using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.GetAsync($"/api/AuditLogs/{audit.Id}"), "GET /api/AuditLogs/{id}", "validBusiness", 200);
        await BusinessCase.Check(await admin.GetAsync($"/api/AuditLogs/{Guid.NewGuid()}"), "GET /api/AuditLogs/{id}", "invalidBusiness", 404);
    }
}
