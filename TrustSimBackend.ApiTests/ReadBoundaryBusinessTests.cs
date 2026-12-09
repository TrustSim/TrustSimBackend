using System.Text.Json;

namespace TrustSimBackend.ApiTests;

/// <summary>Semantic boundary inputs: valid JSON/types, out-of-range values and missing resources.
/// PaginationParams intentionally normalizes bounds; those cases must succeed with bounded output.
/// This is distinct from malformed JSON / type-binding coverage.
/// </summary>
public class ReadBoundaryBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    public static IEnumerable<object[]> NormalizedPages() => new[] {
        "ai/consultant/eval/results", "ai/consultant/sessions", "Auctions", "Auctions/my-pending-settlements", "AuditLogs",
        "Chat/conversations", "Disputes", "Disputes/admin/reviews", "Documents", "Sims", "Sims/admin", "Sims/my-sims",
        "TradeTransactions", "TradeTransactions/admin", "Users/admin", "Users/admin/kyc", "Wallets/admin",
        "Wallets/admin/financial/revenue-history", "Wallets/admin/ledger/journals", "Wallets/admin/transactions",
        "Wallets/admin/withdrawals", "Wallets/statement", "Wallets/transactions"
    }.Select(x => new object[] { "/api/" + x });

    [Theory, MemberData(nameof(NormalizedPages))]
    public async Task OutOfRangePagination_IsNormalizedWithoutUnboundedResults(string path)
    {
        using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.GetAsync(path + "?pageIndex=-1&pageSize=100000"), "GET " + path, "invalidBusiness", 200, body => {
            var data = body.GetProperty("data");
            Assert.Equal(1, data.GetProperty("pageIndex").GetInt32());
            Assert.Equal(100, data.GetProperty("pageSize").GetInt32());
            Assert.InRange(data.GetProperty("items").GetArrayLength(), 0, 100);
            return Task.CompletedTask;
        });
    }

    public static IEnumerable<object[]> BoundaryExports() => new[] {
        "Auctions/export", "AuditLogs/export", "Disputes/export", "Documents/export", "Sims/export", "TradeTransactions/export",
        "Users/admin/export", "Users/admin/kyc/export", "Wallets/admin/transactions/export"
    }.Select(x => new object[] { "/api/" + x });

    [Theory, MemberData(nameof(BoundaryExports))]
    public async Task Export_OutOfRangePaginationStillProducesWorkbook(string path)
    {
        using var admin = await host.Login("admin"); var response = await admin.GetAsync(path + "?pageIndex=-1&pageSize=100000");
        await BusinessCase.Check(response, "GET " + path, "invalidBusiness", 200, async _ => {
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType?.MediaType);
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
            Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
        });
    }

    [Theory]
    [InlineData("Auctions/{id}")]
    [InlineData("Carriers/{id}")]
    [InlineData("SimTransfers/admin/auction/{id}/review")]
    [InlineData("SimTransfers/admin/proof-reviews/{id}")]
    [InlineData("SimTransfers/admin/proof-reviews/{id}/events")]
    [InlineData("Disputes/eligibility?tradeId={id}")]
    public async Task MissingResource_WithWellFormedId_Is404(string route)
    {
        using var admin = await host.Login("admin");
        var endpoint = "GET /api/" + route.Split('?')[0];
        await BusinessCase.Check(await admin.GetAsync("/api/" + route.Replace("{id}", Guid.NewGuid().ToString())), endpoint, "invalidBusiness", 404);
    }

    [Theory]
    [InlineData("Auctions/{id}/bids")]
    [InlineData("ai/valuation/sim/{id}/history")]
    [InlineData("PhonePrefixes?carrierId={id}")]
    [InlineData("SimTransfers/admin/pending-reviews?auctionId={id}")]
    [InlineData("SimTransfers/admin/pending-reviews/by-auction?auctionId={id}")]
    public async Task MissingFilterTarget_ReturnsNoRows(string route)
    {
        using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.GetAsync("/api/" + route.Replace("{id}", Guid.NewGuid().ToString())), "GET /api/" + route.Split('?')[0], "invalidBusiness", 200, body => {
            var data = body.GetProperty("data");
            var items = data.ValueKind == JsonValueKind.Array ? data : data.GetProperty("items");
            Assert.Equal(0, items.GetArrayLength()); return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task RemainingBoundaries_ApplyReviewedBusinessPolicies()
    {
        using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.DeleteAsync($"/api/Carriers/{Guid.NewGuid()}"), "DELETE /api/Carriers/{id}", "invalidBusiness", 404);
        await BusinessCase.Check(await admin.PutAsJsonAsync($"/api/Carriers/{Guid.NewGuid()}", new { carrierName = "Missing carrier" }), "PUT /api/Carriers/{id}", "invalidBusiness", 404);
        await BusinessCase.Check(await admin.GetAsync("/api/ai/consultant/telemetry?lastHours=0"), "GET /api/ai/consultant/telemetry", "invalidBusiness", 200, b => { Assert.Equal(1, b.GetProperty("data").GetProperty("windowHours").GetInt32()); return Task.CompletedTask; });
        await BusinessCase.Check(await admin.GetAsync("/api/Disputes/admin/holds?pageIndex=0&pageSize=0"), "GET /api/Disputes/admin/holds", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.GetAsync("/api/SimTransfers/admin/proof-reviews?view=UNKNOWN"), "GET /api/SimTransfers/admin/proof-reviews", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/MockBankPayout/phase1-request", new { amount = -1 }), "POST /api/MockBankPayout/phase1-request", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Wallets/admin/ledger/simulate-tamper-test", new { sequenceNumber = 0, tamperedAmount = 100 }), "POST /api/Wallets/admin/ledger/simulate-tamper-test", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PostAsync("/api/Wallets/admin/ledger/verify-chain?fromSequence=0&limit=0", null), "POST /api/Wallets/admin/ledger/verify-chain", "invalidBusiness", 400);
        var export = await admin.GetAsync($"/api/PhonePrefixes/export?carrierId={Guid.NewGuid()}");
        await BusinessCase.Check(export, "GET /api/PhonePrefixes/export", "invalidBusiness", 200, async _ => { using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await export.Content.ReadAsByteArrayAsync())); Assert.NotNull(zip.GetEntry("xl/workbook.xml")); });
        await BusinessCase.Check(await admin.GetAsync("/api/Chat/users/search?keyword=absent-synthetic-account&limit=-1"), "GET /api/Chat/users/search", "invalidBusiness", 200, b => { Assert.Equal(0, b.GetProperty("data").GetArrayLength()); return Task.CompletedTask; });
    }
}
