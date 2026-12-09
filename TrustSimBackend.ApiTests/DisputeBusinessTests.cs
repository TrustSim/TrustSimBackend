using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class DisputeBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    private async Task<JsonElement> Create(DomainGraph graph, HttpClient buyer)
    {
        return await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Disputes", new { tradeTransactionId = graph.TradeId, reason = "Synthetic evidence does not match delivered SIM", category = "OTHER", createRequestId = Guid.NewGuid() }), "POST /api/Disputes", "validBusiness", 200);
    }
    private async Task<long> Version(Guid id)
    { using var scope = host.Services.CreateScope(); return await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().DisputeTickets.Where(x => x.Id == id).Select(x => x.Version).SingleAsync(); }

    [Theory]
    [InlineData("claim")]
    [InlineData("reassign")]
    [InlineData("unassign")]
    [InlineData("priority")]
    [InlineData("notes")]
    [InlineData("open")]
    public async Task StaffOperation_RealStateAndBadVersion(string operation)
    {
        var graph = await DomainGraph.Create(host); using var buyer = await host.Login("buyer"); using var admin = await host.Login("admin"); using var staff = await host.Login("consultant");
        var ticket = await Create(graph, buyer); var id = ticket.GetProperty("id").GetGuid();
        if (operation is "reassign" or "unassign" or "notes") Assert.Equal(System.Net.HttpStatusCode.OK, (await staff.PostAsJsonAsync($"/api/Disputes/admin/reviews/{id}/claim", new { expectedVersion = 1 })).StatusCode);
        var client = operation == "notes" ? staff : admin;
        var endpoint = "POST /api/Disputes/admin/reviews/{id}/" + operation;
        await BusinessCase.Check(await client.PostAsJsonAsync($"/api/Disputes/admin/reviews/{id}/{operation}", new { expectedVersion = 0, openRequestId = Guid.Empty }), endpoint, "invalidBusiness", 400);
        await BusinessCase.Check(await client.PostAsJsonAsync($"/api/Disputes/admin/reviews/{id}/{operation}", new { expectedVersion = await Version(id), openRequestId = Guid.NewGuid(), assigneeUserId = host.Users["admin"], reason = "Internal synthetic staff note and reason", isPriority = true, requestId = Guid.NewGuid() }), endpoint, "validBusiness", 200);
        await BusinessCase.Check(await buyer.GetAsync($"/api/Disputes/{id}"), "GET /api/Disputes/{id}", "validBusiness", 200, b => { Assert.DoesNotContain("Internal synthetic staff note", b.GetRawText()); return Task.CompletedTask; });
    }

    [Fact]
    public async Task EvidenceUploadAttachDownload_RealBytesAndPartyIsolation()
    {
        var graph = await DomainGraph.Create(host); using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider"); using var staff = await host.Login("consultant");
        await BusinessCase.Check(await buyer.GetAsync($"/api/Disputes/eligibility?tradeId={graph.TradeId}"), "GET /api/Disputes/eligibility", "validBusiness", 200, b => { Assert.True(b.GetProperty("data").GetProperty("canCreateDispute").GetBoolean()); return Task.CompletedTask; });
        await BusinessCase.Check(await outsider.GetAsync($"/api/Disputes/eligibility?tradeId={graph.TradeId}"), "GET /api/Disputes/eligibility", "ownership", 404);
        using var foreignUpload = EkycBusinessTests.Images("file"); foreignUpload.Add(new StringContent(graph.TradeId.ToString()), "tradeId");
        await BusinessCase.Check(await outsider.PostAsync("/api/Disputes/evidence-uploads", foreignUpload), "POST /api/Disputes/evidence-uploads", "ownership", 403);
        await BusinessCase.Check(await outsider.PostAsJsonAsync("/api/Disputes", new { tradeTransactionId = graph.TradeId, reason = "Outsider cannot create a ticket", category = "OTHER", createRequestId = Guid.NewGuid() }), "POST /api/Disputes", "ownership", 403);
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/Disputes", new { tradeTransactionId = graph.TradeId, reason = "x", category = "OTHER", createRequestId = Guid.NewGuid() }), "POST /api/Disputes", "invalidBusiness", 400);
        using var empty = new MultipartFormDataContent(); empty.Add(new StringContent(graph.TradeId.ToString()), "tradeId"); empty.Add(new ByteArrayContent([]), "file", "empty.png");
        await BusinessCase.Check(await buyer.PostAsync("/api/Disputes/evidence-uploads", empty), "POST /api/Disputes/evidence-uploads", "invalidBusiness", 400);
        using var form = EkycBusinessTests.Images("file"); form.Add(new StringContent(graph.TradeId.ToString()), "tradeId");
        var uploaded = await BusinessCase.Check(await buyer.PostAsync("/api/Disputes/evidence-uploads", form), "POST /api/Disputes/evidence-uploads", "validBusiness", 200);
        var asset = uploaded.GetProperty("assetId").GetGuid(); var ticket = await Create(graph, buyer); var id = ticket.GetProperty("id").GetGuid();
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Disputes/{id}/proofs", new { expectedVersion = await Version(id), assetIds = Array.Empty<Guid>(), requestId = Guid.NewGuid() }), "POST /api/Disputes/{id}/proofs", "invalidBusiness", 400);
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Disputes/{id}/proofs", new { expectedVersion = await Version(id), assetIds = new[] { asset }, requestId = Guid.NewGuid(), reason = "Uploaded synthetic evidence" }), "POST /api/Disputes/{id}/proofs", "validBusiness", 200);
        await BusinessCase.Check(await outsider.PostAsJsonAsync($"/api/Disputes/{id}/proofs", new { expectedVersion = await Version(id), assetIds = new[] { asset }, requestId = Guid.NewGuid() }), "POST /api/Disputes/{id}/proofs", "ownership", 403);
        var filePath = $"/api/Disputes/{id}/proofs/{asset}/content"; var file = await buyer.GetAsync(filePath);
        await BusinessCase.Check(file, "GET /api/Disputes/{id}/proofs/{assetId}/content", "validBusiness", 200, async _ => { Assert.Equal(EkycBusinessTests.Png, await file.Content.ReadAsByteArrayAsync()); Assert.Contains("no-store", file.Headers.CacheControl?.ToString()); });
        await BusinessCase.Check(await outsider.GetAsync(filePath), "GET /api/Disputes/{id}/proofs/{assetId}/content", "ownership", 404);
        foreach (var (path, endpoint, client) in new[] {
            ($"/api/Disputes/{id}/events", "GET /api/Disputes/{id}/events", buyer),
            ($"/api/Disputes/admin/reviews/{id}", "GET /api/Disputes/admin/reviews/{id}", staff),
            ($"/api/Disputes/admin/reviews/{id}/events", "GET /api/Disputes/admin/reviews/{id}/events", staff) })
            await BusinessCase.Check(await client.GetAsync(path), endpoint, "validBusiness", 200);
        await BusinessCase.Check(await outsider.GetAsync($"/api/Disputes/{id}"), "GET /api/Disputes/{id}", "ownership", 404);
        await BusinessCase.Check(await outsider.GetAsync($"/api/Disputes/{id}/events"), "GET /api/Disputes/{id}/events", "ownership", 404);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolution_SeparateResumeOrFinancialSettlement(bool refund)
    {
        var graph = await DomainGraph.Create(host); if (refund) await graph.HoldEscrow(host);
        using var buyer = await host.Login("buyer"); using var staff = await host.Login("consultant"); using var admin = await host.Login("admin");
        var ticket = await Create(graph, buyer); var id = ticket.GetProperty("id").GetGuid();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await staff.PostAsJsonAsync($"/api/Disputes/admin/reviews/{id}/claim", new { expectedVersion = 1 })).StatusCode);
        await BusinessCase.Check(await staff.PostAsJsonAsync($"/api/Disputes/{id}/resolve", new { expectedVersion = await Version(id), resolutionStatus = "UNKNOWN", resolutionNotes = "Invalid synthetic outcome" }), "POST /api/Disputes/{id}/resolve", "invalidBusiness", 400);
        await BusinessCase.Check(await staff.PostAsJsonAsync($"/api/Disputes/{id}/resolve", new { expectedVersion = await Version(id), resolutionStatus = refund ? "RESOLVED_FAVOR_BUYER" : "REJECTED", resolutionNotes = "Reviewed independent synthetic evidence" }), "POST /api/Disputes/{id}/resolve", "validBusiness", 200);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); var hold = await db.TradeDisputeHolds.AsNoTracking().SingleAsync(x => x.TradeId == graph.TradeId);
        if (!refund)
        {
            await BusinessCase.Check(await staff.PostAsJsonAsync($"/api/Disputes/admin/holds/{hold.Id}/resume", new { expectedVersion = hold.Version, reason = "Resume by non-admin" }), "POST /api/Disputes/admin/holds/{id}/resume", "ownership", 403);
            await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/Disputes/admin/holds/{hold.Id}/resume", new { expectedVersion = hold.Version, reason = "Continue after rejecting dispute" }), "POST /api/Disputes/admin/holds/{id}/resume", "validBusiness", 200, async _ => Assert.NotNull((await db.TradeDisputeHolds.AsNoTracking().SingleAsync(x => x.Id == hold.Id)).ReleasedAtUtc));
        }
        else
        {
            var preview = await BusinessCase.Check(await admin.GetAsync($"/api/Disputes/admin/reviews/{id}/settlement"), "GET /api/Disputes/admin/reviews/{id}/settlement", "validBusiness", 200);
            var request = new { expectedVersion = await Version(id), expectedHoldVersion = hold.Version, requestId = Guid.NewGuid(), action = "BUYER_REFUND", reason = "Return synthetic funds to buyer after reviewed evidence", transferNotCompletedConfirmed = true };
            await BusinessCase.Check(await staff.PostAsJsonAsync($"/api/Disputes/admin/reviews/{id}/settlement", request), "POST /api/Disputes/admin/reviews/{id}/settlement", "ownership", 403);
            await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/Disputes/admin/reviews/{id}/settlement", request), "POST /api/Disputes/admin/reviews/{id}/settlement", "validBusiness", 200, async _ => Assert.Equal(EscrowStatus.REFUNDED, (await db.Escrows.AsNoTracking().SingleAsync(x => x.TradeTransactionId == graph.TradeId)).EscrowStatus));
        }
    }

    [Fact]
    public async Task StaffPartyCannotManageOwnDispute()
    {
        var graph = await DomainGraph.Create(host); using var buyer = await host.Login("buyer"); using var admin = await host.Login("admin");
        using (var scope = host.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
            await db.TradeTransactions.Where(x => x.Id == graph.TradeId).ExecuteUpdateAsync(s => s.SetProperty(x => x.SellerId, host.Users["admin"]));
            await db.Auctions.Where(x => x.Id == graph.AuctionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.AuthorId, host.Users["admin"]));
            await db.SimOwnerships.Where(x => x.SimNumberId == graph.SimId).ExecuteUpdateAsync(s => s.SetProperty(x => x.UserAccountId, host.Users["admin"])); }
        var ticket = await Create(graph, buyer); var id = ticket.GetProperty("id").GetGuid();
        foreach (var suffix in new[] { "", "/events", "/settlement" })
            await BusinessCase.Check(await admin.GetAsync($"/api/Disputes/admin/reviews/{id}{suffix}"), "GET /api/Disputes/admin/reviews/{id}" + suffix, "ownership", 403);
        foreach (var operation in new[] { "claim", "reassign", "unassign", "priority", "notes", "open" })
            await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/Disputes/admin/reviews/{id}/{operation}", new { expectedVersion = 1, openRequestId = Guid.NewGuid(), assigneeUserId = host.Users["consultant"], reason = "Related staff must not manage this dispute", requestId = Guid.NewGuid(), isPriority = true }), "POST /api/Disputes/admin/reviews/{id}/" + operation, "ownership", 403);
    }
}
