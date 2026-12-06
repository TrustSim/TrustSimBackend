using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class TradeBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task TradeQueries_DetailCodeAndTransfer_OwnerAndOutsider()
    {
        var graph = await DomainGraph.Create(host); using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        foreach (var (path, endpoint) in new[] {
            ($"/api/TradeTransactions/{graph.TradeId}", "GET /api/TradeTransactions/{id}"),
            ($"/api/TradeTransactions/code/{graph.TradeCode}", "GET /api/TradeTransactions/code/{tradeCode}"),
            ($"/api/SimTransfers/{graph.TradeId}", "GET /api/SimTransfers/{tradeId}"),
            ($"/api/SimTransfers/by-auction/{graph.AuctionId}", "GET /api/SimTransfers/by-auction/{auctionId}") })
        {
            await BusinessCase.Check(await buyer.GetAsync(path), endpoint, "validBusiness", 200);
            await BusinessCase.Check(await outsider.GetAsync(path), endpoint, "ownership", 403);
        }
        await BusinessCase.Check(await buyer.GetAsync($"/api/TradeTransactions/{Guid.NewGuid()}"), "GET /api/TradeTransactions/{id}", "invalidBusiness", 404);
        await BusinessCase.Check(await buyer.GetAsync("/api/TradeTransactions/code/TRD-NOT-FOUND"), "GET /api/TradeTransactions/code/{tradeCode}", "invalidBusiness", 404);
    }

    [Fact]
    public async Task TradeCreate_ValidForeignKeyGraph_RejectsSelfTrade()
    {
        var graph = await DomainGraph.Create(host); using var buyer = await host.Login("buyer");
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/TradeTransactions", new { auctionId = graph.AuctionId, sellerId = host.Users["buyer"], simNumberId = graph.SimId, escrowAmount = 1000000 }), "POST /api/TradeTransactions", "invalidBusiness", 400);
        // A separate auction is required by the one-trade-per-auction invariant; remove only the synthetic precondition trade.
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
            await db.TransferContracts.Where(x => x.Id == graph.ContractId).ExecuteDeleteAsync(); await db.SimTransfers.Where(x => x.Id == graph.TransferId).ExecuteDeleteAsync(); await db.TradeTransactions.Where(x => x.Id == graph.TradeId).ExecuteDeleteAsync();
        }
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/TradeTransactions", new { auctionId = graph.AuctionId, sellerId = host.Users["seller"], simNumberId = graph.SimId, escrowAmount = 1000000, buyerId = host.Users["outsider"] }), "POST /api/TradeTransactions", "validBusiness|ownership", 200, b => { Assert.Equal(host.Users["buyer"], b.GetProperty("data").GetProperty("buyerId").GetGuid()); return Task.CompletedTask; });
    }

    [Fact]
    public async Task StatusChange_ValidStateIsPersisted()
    {
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.PatchAsync($"/api/TradeTransactions/{graph.TradeId}/status?newStatus=PendingTransfer", null), "PATCH /api/TradeTransactions/{id}/status", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.Equal(TradeTransactionStatus.PendingTransfer, (await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().TradeTransactions.SingleAsync(x => x.Id == graph.TradeId)).TradeTransactionStatus); });
        await BusinessCase.Check(await admin.PatchAsync($"/api/TradeTransactions/{graph.TradeId}/status?newStatus=NOT_A_STATUS", null), "PATCH /api/TradeTransactions/{id}/status", "invalidBusiness", 400);
    }

    [Fact]
    public async Task UnfundedTradeMustNotSkipToCompleted()
    {
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingEscrow); using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.PatchAsync($"/api/TradeTransactions/{graph.TradeId}/status?newStatus=Completed", null), "PATCH /api/TradeTransactions/{id}/status", "invalidBusiness", 409);
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("liquidation/preview")]
    public async Task ContractPreviews_RealTemplateAndOwnership(string action)
    {
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await buyer.GetAsync($"/api/Contracts/{graph.TradeId}/{action}"), $"GET /api/Contracts/{{tradeId}}/{action}", "validBusiness", 200);
        await BusinessCase.Check(await outsider.GetAsync($"/api/Contracts/{graph.TradeId}/{action}"), $"GET /api/Contracts/{{tradeId}}/{action}", "ownership", 403);
        await BusinessCase.Check(await buyer.GetAsync($"/api/Contracts/{Guid.NewGuid()}/{action}"), $"GET /api/Contracts/{{tradeId}}/{action}", "invalidBusiness", 404);
    }

    [Theory]
    [InlineData("download")]
    [InlineData("liquidation/download")]
    [InlineData("winning-notice")]
    public async Task Downloads_AuthorizeBeforeRedirectingToKnownAsset(string action)
    {
        var graph = await DomainGraph.Create(host); using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        using var pdfScope = host.Services.CreateScope();
        var pdfBytes = await pdfScope.ServiceProvider.GetRequiredService<IPdfContractService>().GenerateRawPdfBytesAsync(graph.TradeId, false);
        var url = await host.Storage.UploadImageBytesAsync(pdfBytes, "test.pdf", "contracts", "application/pdf");
        using (var scope = host.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); var contract = await db.TransferContracts.SingleAsync(x => x.Id == graph.ContractId);
            contract.DocumentUrl = url; contract.WinningNoticeUrl = url; contract.LiquidationDocumentUrl = url; await db.SaveChangesAsync(); }
        var response = await buyer.GetAsync($"/api/Contracts/{graph.TradeId}/{action}");
        await BusinessCase.Check(response, $"GET /api/Contracts/{{tradeId}}/{action}", "validBusiness", 302, _ => { Assert.Equal(url, response.Headers.Location?.ToString()); return Task.CompletedTask; });
        await BusinessCase.Check(await outsider.GetAsync($"/api/Contracts/{graph.TradeId}/{action}"), $"GET /api/Contracts/{{tradeId}}/{action}", "ownership", 403);
        await BusinessCase.Check(await buyer.GetAsync($"/api/Contracts/{Guid.NewGuid()}/{action}"), $"GET /api/Contracts/{{tradeId}}/{action}", "invalidBusiness", 404);
    }

    [Fact]
    public async Task InAppSigning_RealPdfSnapshotRealCrypto_WrongPinOutsiderAndReplay()
    {
        await DomainGraph.EnableSigning(host, "buyer"); await DomainGraph.EnableSigning(host, "seller");
        var graph = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        var payload = new { pin = SignatureBusinessTests.Pin, strokes = SignatureBusinessTests.Strokes };
        await BusinessCase.Check(await outsider.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/inapp-sign", payload), "POST /api/Contracts/{tradeId}/inapp-sign", "ownership", 403);
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/inapp-sign", new { pin = "000000", strokes = SignatureBusinessTests.Strokes }), "POST /api/Contracts/{tradeId}/inapp-sign", "invalidBusiness", 400);
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/inapp-sign", payload), "POST /api/Contracts/{tradeId}/inapp-sign", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); var signature = await db.DigitalSignatures.SingleAsync(x => x.TransferContractId == graph.ContractId);
            Assert.Equal("SOFTHSM_MOBILE", signature.AuthMethod); Assert.False(string.IsNullOrWhiteSpace(signature.CryptographicSignature));
            var metadata = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(signature.AuditMetadataJson!);
            Assert.True(await scope.ServiceProvider.GetRequiredService<IUserMobileSigningService>().VerifyUserSignatureAsync(metadata.GetProperty("HsmKeyLabel").GetString()!, metadata.GetProperty("SignedDocumentHash").GetString()!, signature.CryptographicSignature!, signature.PublicKey)); });
        // Backend currently defines repeat signing as an error; persistence must still contain exactly one signature.
        await BusinessCase.Check(await buyer.PostAsJsonAsync($"/api/Contracts/{graph.TradeId}/inapp-sign", payload), "POST /api/Contracts/{tradeId}/inapp-sign", "replay", 400);
    }
}
