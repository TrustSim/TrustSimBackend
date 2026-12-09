using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class FailureRecoveryTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task HsmFailure_DoesNotRecordSignature_AndRetrySucceedsOnce()
    {
        await DomainGraph.EnableSigning(host, "buyer"); var g = await DomainGraph.Create(host, TradeTransactionStatus.PendingSignature); using var buyer = await host.Login("buyer");
        var payload = new { pin = SignatureBusinessTests.Pin, strokes = SignatureBusinessTests.Strokes };
        host.Hsm.FailRequests = true;
        try
        {
            var response = await buyer.PostAsJsonAsync($"/api/Contracts/{g.TradeId}/inapp-sign", payload);
            Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
            using var scope = host.Services.CreateScope(); Assert.False(await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().DigitalSignatures.AnyAsync(x => x.TransferContractId == g.ContractId));
        }
        finally { host.Hsm.FailRequests = false; }
        Assert.True((await buyer.PostAsJsonAsync($"/api/Contracts/{g.TradeId}/inapp-sign", payload)).IsSuccessStatusCode);
        using var verification = host.Services.CreateScope(); Assert.Equal(1, await verification.ServiceProvider.GetRequiredService<TrustSimDbContext>().DigitalSignatures.CountAsync(x => x.TransferContractId == g.ContractId));
    }

    [Fact]
    public async Task StorageFailure_DoesNotPublishProof_AndRetryIsSafe()
    {
        var g = await DomainGraph.Create(host); using var seller = await host.Login("seller");
        host.Storage.FailUploads = true;
        try
        {
            using var image = EkycBusinessTests.Images("Files"); var failed = await seller.PostAsync($"/api/SimTransfers/{g.TradeId}/proofs", image);
            Assert.Equal(System.Net.HttpStatusCode.InternalServerError, failed.StatusCode);
            using var scope = host.Services.CreateScope(); Assert.False(await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().TransferProofs.AnyAsync(x => x.AuctionId == g.AuctionId));
        }
        finally { host.Storage.FailUploads = false; }
        using var retry = EkycBusinessTests.Images("Files"); Assert.True((await seller.PostAsync($"/api/SimTransfers/{g.TradeId}/proofs", retry)).IsSuccessStatusCode);
        using var verification = host.Services.CreateScope(); Assert.Equal(1, await verification.ServiceProvider.GetRequiredService<TrustSimDbContext>().TransferProofs.CountAsync(x => x.AuctionId == g.AuctionId));
    }
}
