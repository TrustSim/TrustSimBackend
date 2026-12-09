using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class ProofBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    private async Task<(DomainGraph Graph, Guid ProofId, Guid ImageId)> Seed()
    {
        var graph = await DomainGraph.Create(host);
        var url = await host.Storage.UploadImageBytesAsync(EkycBusinessTests.Png, "proof.png", "proofs", "image/png");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var proof = new TransferProof { Id = Guid.NewGuid(), AuctionId = graph.AuctionId, SimTransferId = graph.TransferId, SubmittedByUserId = host.Users["seller"], ProofStatus = ProofStatus.PENDING, ProofType = TransferProofType.SELLER_HANDOVER, Version = 1 };
        var image = new TransferProofImage { Id = Guid.NewGuid(), TransferProofId = proof.Id, ImageUrl = url, ContentType = "image/png", FileName = "proof.png", FileSizeBytes = EkycBusinessTests.Png.Length }; proof.AddImage(image);
        db.TransferProofs.Add(proof); (await db.SimTransfers.SingleAsync(x => x.Id == graph.TransferId)).SimTransferStatus = SimTransferStatus.SELLER_PROOF_SUBMITTED;
        await db.SaveChangesAsync(); return (graph, proof.Id, image.Id);
    }
    private async Task<long> Version(Guid id)
    { using var scope = host.Services.CreateScope(); return await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().TransferProofs.Where(x => x.Id == id).Select(x => x.Version).SingleAsync(); }

    [Theory]
    [InlineData("open")]
    [InlineData("claim")]
    [InlineData("priority")]
    [InlineData("reassign")]
    [InlineData("unassign")]
    public async Task ReviewOperations_ValidAndStaleVersion(string operation)
    {
        var fixture = await Seed(); var id = fixture.ProofId; using var admin = await host.Login("admin"); using var staff = await host.Login("consultant");
        if (operation is "reassign" or "unassign") Assert.Equal(System.Net.HttpStatusCode.OK, (await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{id}/claim", new { expectedVersion = 1 })).StatusCode);
        var version = await Version(id);
        object payload = new { expectedVersion = version, openRequestId = Guid.NewGuid(), reason = "Synthetic workflow test reason", isPriority = true, assigneeUserId = host.Users["admin"], reviewDueAt = DateTime.UtcNow.AddDays(1) };
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{id}/{operation}", payload), $"POST /api/SimTransfers/admin/proof-reviews/{{proofId}}/{operation}", "validBusiness", 200);
        if (operation != "open") await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{id}/{operation}", new { expectedVersion = 0, reason = "Stale version test", isPriority = false, assigneeUserId = host.Users["consultant"] }), $"POST /api/SimTransfers/admin/proof-reviews/{{proofId}}/{operation}", "invalidBusiness", 400);
        else await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{id}/{operation}", new { openRequestId = Guid.Empty }), $"POST /api/SimTransfers/admin/proof-reviews/{{proofId}}/{operation}", "invalidBusiness", 400);
    }

    [Fact]
    public async Task ReviewDetailEventsAndImage_AuthorizedAndPrivate()
    {
        var fixture = await Seed(); using var staff = await host.Login("consultant"); using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        foreach (var (path, endpoint) in new[] {
            ($"/api/SimTransfers/admin/proof-reviews/{fixture.ProofId}", "GET /api/SimTransfers/admin/proof-reviews/{proofId}"),
            ($"/api/SimTransfers/admin/proof-reviews/{fixture.ProofId}/events", "GET /api/SimTransfers/admin/proof-reviews/{proofId}/events"),
            ($"/api/SimTransfers/admin/auction/{fixture.Graph.AuctionId}/review", "GET /api/SimTransfers/admin/auction/{auctionId}/review") })
        {
            await BusinessCase.Check(await staff.GetAsync(path), endpoint, "validBusiness", 200);
        }
        var imagePath = $"/api/SimTransfers/proofs/{fixture.ProofId}/images/{fixture.ImageId}/content";
        var image = await buyer.GetAsync(imagePath);
        await BusinessCase.Check(image, "GET /api/SimTransfers/proofs/{transferProofId}/images/{imageId}/content", "validBusiness", 200, async _ => Assert.Equal(EkycBusinessTests.Png, await image.Content.ReadAsByteArrayAsync()));
        await BusinessCase.Check(await outsider.GetAsync(imagePath), "GET /api/SimTransfers/proofs/{transferProofId}/images/{imageId}/content", "ownership", 403);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProofUpload_ByTradeAndAuction_RejectsEmptyAndOutsider(bool byAuction)
    {
        var graph = await DomainGraph.Create(host); using var seller = await host.Login("seller"); using var outsider = await host.Login("outsider");
        var path = byAuction ? $"/api/SimTransfers/by-auction/{graph.AuctionId}/proofs" : $"/api/SimTransfers/{graph.TradeId}/proofs";
        var endpoint = byAuction ? "POST /api/SimTransfers/by-auction/{auctionId}/proofs" : "POST /api/SimTransfers/{tradeId}/proofs";
        using var empty = new MultipartFormDataContent(); await BusinessCase.Check(await seller.PostAsync(path, empty), endpoint, "invalidBusiness", 400);
        using var foreign = EkycBusinessTests.Images("Files"); await BusinessCase.Check(await outsider.PostAsync(path, foreign), endpoint, "ownership", 403);
        using var form = EkycBusinessTests.Images("Files"); form.Add(new StringContent("SELLER_HANDOVER"), "ProofType"); form.Add(new StringContent(Guid.NewGuid().ToString("N")), "IdempotencyKey");
        await BusinessCase.Check(await seller.PostAsync(path, form), endpoint, "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.True(await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().TransferProofs.AnyAsync(x => x.AuctionId == graph.AuctionId && x.SubmittedByUserId == host.Users["seller"])); });
    }

    [Fact]
    public async Task WithdrawPendingProof_IsOwnerOnlyAndPreservesHistory()
    {
        var fixture = await Seed(); using var seller = await host.Login("seller"); using var buyer = await host.Login("buyer");
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/SimTransfers/proofs/{fixture.ProofId}/withdraw", new { expectedVersion = 1, reason = "Wrong owner" }), "POST /api/SimTransfers/proofs/{transferProofId}/withdraw", "ownership", 403);
        await BusinessCase.Check(await seller.PostAsJsonAsync($"/api/SimTransfers/proofs/{fixture.ProofId}/withdraw", new { expectedVersion = 1, reason = "Resubmit corrected evidence" }), "POST /api/SimTransfers/proofs/{transferProofId}/withdraw", "validBusiness", 200);
    }

    [Fact]
    public async Task ApproveProof_RequiresClaimAndChangesTransferState()
    {
        var fixture = await Seed(); using var staff = await host.Login("consultant");
        await BusinessCase.Check(await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proofs/{fixture.ProofId}/review", new { expectedVersion = 1, isApproved = true }), "POST /api/SimTransfers/admin/proofs/{transferProofId}/review", "invalidBusiness", 409);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{fixture.ProofId}/claim", new { expectedVersion = 1 })).StatusCode);
        await BusinessCase.Check(await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proofs/{fixture.ProofId}/review", new { expectedVersion = 2, isApproved = true }), "POST /api/SimTransfers/admin/proofs/{transferProofId}/review", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.Equal(ProofStatus.APPROVED, (await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().TransferProofs.SingleAsync(x => x.Id == fixture.ProofId)).ProofStatus); });
    }

    [Fact]
    public async Task Reassign_MustRejectStaffWhoIsPartyToTrade()
    {
        var fixture = await Seed(); using var admin = await host.Login("admin");
        using (var scope = host.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); await db.TradeTransactions.Where(x => x.Id == fixture.Graph.TradeId).ExecuteUpdateAsync(s => s.SetProperty(x => x.BuyerId, host.Users["consultant"])); }
        Assert.True((await admin.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{fixture.ProofId}/claim", new { expectedVersion = 1 })).IsSuccessStatusCode);
        await BusinessCase.Check(await admin.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{fixture.ProofId}/reassign", new { expectedVersion = 2, assigneeUserId = host.Users["consultant"], reason = "Related staff cannot review their own purchase" }), "POST /api/SimTransfers/admin/proof-reviews/{proofId}/reassign", "ownership", 403);
    }
}
