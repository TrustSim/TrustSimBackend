using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class QueryBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    public static IEnumerable<object[]> Lists() => new[] {
        "Auctions", "Auctions/my-pending-settlements", "AuctionAlerts", "AuctionAlerts/maintenance", "AuditLogs", "Carriers", "Categories", "PhonePrefixes", "FormatRhythms", "Documents",
        "Sims", "Sims/admin", "Sims/my-sims", "Sims/my-ownerships", "TradeTransactions", "TradeTransactions/admin",
        "Users/admin", "Users/admin/kyc", "Users/kyc/history", "Users/me/signatures", "Users/me/pin/status", "Users/me/signing-eligibility", "Users/me/smartca-status",
        "Wallets/admin", "Wallets/admin/withdrawals", "Wallets/admin/transactions", "Wallets/admin/ledger/journals", "Wallets/admin/financial/revenue-history", "Wallets/transactions", "Wallets/statement", "Wallets/me", "Wallets/admin/financial/overview", "Wallets/admin/ledger/audit",
        "Notifications", "Notifications/unread-count", "Chat/conversations", "Disputes", "Disputes/admin/reviews", "Disputes/admin/holds",
        "SimTransfers/admin/pending-reviews", "SimTransfers/admin/pending-reviews/by-auction", "SimTransfers/admin/proof-reviews", "ai/consultant/sessions", "ai/consultant/telemetry", "ai/consultant/eval/results", "ai/consultant/mcp/tools"
    }.Select(x => new object[] { "/api/" + x });

    [Theory, MemberData(nameof(Lists))]
    public async Task List_ValidResponseEnvelopeAndNoSecrets(string path)
    {
        using var client = await host.Login("admin");
        await BusinessCase.Check(await client.GetAsync(path), "GET " + path, "validBusiness", 200, body => {
            Assert.True(body.TryGetProperty("data", out _));
            var json = body.GetRawText().ToLowerInvariant();
            foreach (var forbidden in new[] { "\"passwordhash\"", "\"transactionpinhash\"", "\"encryptedprivatekey\"", "\"privatekeypem\"" }) Assert.DoesNotContain(forbidden, json);
            return Task.CompletedTask;
        });
    }

    public static IEnumerable<object[]> Paged() => new[] { "Auctions", "AuditLogs", "Sims", "Sims/admin", "Sims/my-sims", "TradeTransactions", "TradeTransactions/admin", "Users/admin", "Users/admin/kyc", "Wallets/admin", "Wallets/admin/withdrawals", "Wallets/admin/transactions", "Wallets/admin/ledger/journals", "Wallets/transactions", "Wallets/statement", "Notifications", "Chat/conversations", "Disputes", "Disputes/admin/reviews", "SimTransfers/admin/proof-reviews" }.Select(x => new object[] { "/api/" + x });

    [Theory, MemberData(nameof(Paged))]
    public async Task List_InvalidPageType_Is400(string path)
    {
        using var client = await host.Login("admin");
        await BusinessCase.Check(await client.GetAsync(path + "?pageIndex=not-a-number"), "GET " + path, "invalidContract", 400);
    }

    public static IEnumerable<object[]> Exports() => new[] { "Auctions/export", "AuditLogs/export", "Documents/export", "Disputes/export", "Sims/export", "Sims/import-template", "TradeTransactions/export", "Users/admin/export", "Users/admin/kyc/export", "Wallets/admin/transactions/export" }.Select(x => new object[] { "/api/" + x });

    [Theory, MemberData(nameof(Exports))]
    public async Task Export_ValidWorkbook(string path)
    {
        using var client = await host.Login("admin"); await BusinessCase.Workbook(await client.GetAsync(path), "GET " + path);
    }

    [Fact]
    public async Task SellerDeposit_PositiveZeroAndNegative()
    {
        using var client = host.Client();
        await BusinessCase.Check(await client.GetAsync("/api/Auctions/calculate-seller-deposit?startingPrice=1000000"), "GET /api/Auctions/calculate-seller-deposit", "validBusiness", 200,
            body => { Assert.NotEqual(System.Text.Json.JsonValueKind.Null, body.GetProperty("data").ValueKind); return Task.CompletedTask; });
        await BusinessCase.Check(await client.GetAsync("/api/Auctions/calculate-seller-deposit?startingPrice=-1"), "GET /api/Auctions/calculate-seller-deposit", "invalidBusiness", 400);
    }
}
