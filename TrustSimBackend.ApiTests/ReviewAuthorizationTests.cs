using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class ReviewAuthorizationTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task AdminMustNotApproveOwnEkyc()
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var admin = await db.UserAccounts.Include(x => x.UserProfile).SingleAsync(x => x.Id == host.Users["admin"]);
        var draft = new IdentityVerification { UserProfileId = admin.UserProfile!.Id, OcrRawData = "{}", ReviewExpiresAt = DateTime.UtcNow.AddMinutes(30),
            ReviewedDataJson = JsonSerializer.Serialize(new EkycReviewedData("Test Admin", "012345678901", "1995-03-25", "Test residence")), UserConfirmedAt = DateTime.UtcNow };
        db.IdentityVerifications.Add(draft); await db.SaveChangesAsync();
        using var client = await host.Login("admin");
        var response = await client.PostAsJsonAsync($"/api/Users/admin/kyc/{draft.Id}/review", new { status = "VERIFIED", expectedVersion = draft.ReviewVersion, evidenceChecked = true });
        await BusinessCase.Check(response, "POST /api/Users/admin/kyc/{verificationId}/review", "ownership", 403);
        db.ChangeTracker.Clear(); Assert.NotEqual(VerificationStatus.VERIFIED, (await db.UserProfiles.SingleAsync(x => x.Id == draft.UserProfileId)).VerificationStatus);
    }

    private async Task<Guid> SeedProof(bool staffIsSeller)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var seller = staffIsSeller ? host.Users["consultant"] : host.Users["seller"];
        var prefix = await db.PhonePrefixes.FirstOrDefaultAsync(x => x.PrefixValue == "098")
            ?? new PhonePrefix { PrefixValue = "098", SimCarrier = new SimCarrier { CarrierName = "Test Carrier", CarrierCode = Guid.NewGuid().ToString("N")[..8] } };
        var sim = new SimNumber { PhoneNumber = "098" + Random.Shared.Next(1000000, 9999999), PhonePrefix = prefix };
        var auction = new Auction { AuctionCode = Guid.NewGuid().ToString("N"), AuthorId = seller, SimNumber = sim, CurrentPrice = 10000000m };
        var trade = new TradeTransaction { TradeTransactionCode = Guid.NewGuid().ToString("N"), Auction = auction, BuyerId = host.Users["buyer"], SellerId = seller, SimNumber = sim, TradeTransactionStatus = TradeTransactionStatus.PendingTransfer };
        var transfer = new SimTransfer { TradeTransaction = trade, SimTransferStatus = SimTransferStatus.SELLER_PROOF_SUBMITTED };
        var proof = new TransferProof { Auction = auction, SimTransfer = transfer, SubmittedByUserId = seller, ProofType = TransferProofType.SELLER_HANDOVER, ProofStatus = ProofStatus.PENDING, Version = 1 };
        db.TransferProofs.Add(proof); await db.SaveChangesAsync(); return proof.Id;
    }
    [Fact]
    public async Task ConsultantCannotClaimOwnSellerProof()
    {
        var id = await SeedProof(true); using var staff = await host.Login("consultant");
        var response = await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{id}/claim", new { expectedVersion = 1 });
        await BusinessCase.Check(response, "POST /api/SimTransfers/admin/proof-reviews/{proofId}/claim", "ownership", 403);
    }
    [Fact]
    public async Task ConsultantCannotApproveOwnSellerProof()
    {
        var id = await SeedProof(true); using var staff = await host.Login("consultant");
        var claim = await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{id}/claim", new { expectedVersion = 1 });
        // Either claim rejects the conflict, or the review must reject it before approving evidence.
        if (claim.StatusCode == HttpStatusCode.Forbidden) return;
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        var response = await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proofs/{id}/review", new { expectedVersion = 2, isApproved = true });
        await BusinessCase.Check(response, "POST /api/SimTransfers/admin/proofs/{transferProofId}/review", "ownership", 403);
    }
    [Fact]
    public async Task OtherStaffCannotReviewAssignedProof_AndAssignedStaffCanApproveSeller()
    {
        var id = await SeedProof(false); using var staff = await host.Login("consultant"); using var admin = await host.Login("admin");
        Assert.Equal(HttpStatusCode.OK, (await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proof-reviews/{id}/claim", new { expectedVersion = 1 })).StatusCode);
        var denied = await admin.PostAsJsonAsync($"/api/SimTransfers/admin/proofs/{id}/review", new { expectedVersion = 2, isApproved = true });
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var approved = await staff.PostAsJsonAsync($"/api/SimTransfers/admin/proofs/{id}/review", new { expectedVersion = 2, isApproved = true });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        Assert.Equal(ProofStatus.APPROVED, (await db.TransferProofs.SingleAsync(x => x.Id == id)).ProofStatus);
    }
}
