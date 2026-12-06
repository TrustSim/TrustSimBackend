using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class AiBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task Chat_OfflineSupportedPath_PersistsMessagesAndIsolatesSession()
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/ai/consultant/chat", new { message = "" }), "POST /api/ai/consultant/chat", "invalidBusiness", 400);
        var reply = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/ai/consultant/chat", new { message = "Tìm SIM Viettel dưới 5 triệu" }), "POST /api/ai/consultant/chat", "validBusiness", 200, b => { Assert.False(string.IsNullOrWhiteSpace(b.GetProperty("data").GetProperty("replyContent").GetString())); return Task.CompletedTask; });
        var id = reply.GetProperty("sessionId").GetGuid();
        await BusinessCase.Check(await buyer.GetAsync($"/api/ai/consultant/sessions/{id}/messages"), "GET /api/ai/consultant/sessions/{sessionId}/messages", "validBusiness", 200);
        await BusinessCase.Check(await outsider.GetAsync($"/api/ai/consultant/sessions/{id}/messages"), "GET /api/ai/consultant/sessions/{sessionId}/messages", "ownership", 403);
        await BusinessCase.Check(await outsider.PostAsJsonAsync("/api/ai/consultant/chat", new { sessionId = id, message = "Access someone else session" }), "POST /api/ai/consultant/chat", "ownership", 403);
    }

    [Fact]
    public async Task ChatStream_HasSseFramesAndTerminalEvent()
    {
        using var buyer = await host.Login("buyer"); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/ai/consultant/chat/stream", new { message = "" }), "POST /api/ai/consultant/chat/stream", "invalidBusiness", 400);
        var response = await buyer.PostAsJsonAsync("/api/ai/consultant/chat/stream", new { message = "Tư vấn SIM đầu 095" }, timeout.Token);
        await BusinessCase.Check(response, "POST /api/ai/consultant/chat/stream", "validBusiness", 200, async _ => {
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType); var text = await response.Content.ReadAsStringAsync(timeout.Token);
            Assert.Contains("event: session\n", text); Assert.Contains("event: done\n", text); Assert.Contains("data: ", text);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Valuation_RealMathPersistenceHistoryAndApplyOwnership(bool outsiderApply)
    {
        var graph = await DomainGraph.Create(host); using var seller = await host.Login("seller"); using var outsider = await host.Login("outsider");
        await BusinessCase.Check(await seller.PostAsJsonAsync("/api/ai/valuation/estimate", new { }), "POST /api/ai/valuation/estimate", "invalidBusiness", 400);
        var valuation = await BusinessCase.Check(await seller.PostAsJsonAsync("/api/ai/valuation/estimate", new { simNumberId = graph.SimId }), "POST /api/ai/valuation/estimate", "validBusiness", 200, b => {
            var d = b.GetProperty("data"); Assert.True(d.GetProperty("minPrice").GetDecimal() > 0); Assert.True(d.GetProperty("minPrice").GetDecimal() <= d.GetProperty("suggestedPrice").GetDecimal()); Assert.True(d.GetProperty("suggestedPrice").GetDecimal() <= d.GetProperty("maxPrice").GetDecimal()); return Task.CompletedTask; });
        var id = valuation.GetProperty("valuationId").GetGuid();
        await BusinessCase.Check(await seller.GetAsync($"/api/ai/valuation/sim/{graph.SimId}/history"), "GET /api/ai/valuation/sim/{simNumberId}/history", "validBusiness", 200, b => { Assert.Contains(id.ToString(), b.GetRawText()); return Task.CompletedTask; });
        await BusinessCase.Check(await seller.PostAsync($"/api/ai/valuation/apply/{Guid.NewGuid()}", null), "POST /api/ai/valuation/apply/{valuationId}", "invalidBusiness", 404);
        await BusinessCase.Check(await (outsiderApply ? outsider : seller).PostAsync($"/api/ai/valuation/apply/{id}", null), "POST /api/ai/valuation/apply/{valuationId}", outsiderApply ? "ownership" : "validBusiness", outsiderApply ? 403 : 200,
            outsiderApply ? null : async _ => { using var scope = host.Services.CreateScope(); Assert.Equal(valuation.GetProperty("suggestedPrice").GetDecimal(), (await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().SimNumbers.SingleAsync(x => x.Id == graph.SimId)).Price); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValuationAsyncAndStream_CompleteAndRejectForeignJob(bool directStream)
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider"); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var action = directStream ? "estimate/stream" : "estimate/async";
        await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/ai/valuation/" + action, new { }), "POST /api/ai/valuation/" + action, "invalidBusiness", 400);
        if (directStream)
        {
            var response = await buyer.PostAsJsonAsync("/api/ai/valuation/estimate/stream", new { phoneNumber = "0951234567" }, timeout.Token);
            await BusinessCase.Check(response, "POST /api/ai/valuation/estimate/stream", "validBusiness", 200, async _ => {
                Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType); Assert.Contains("event: completed\n", await response.Content.ReadAsStringAsync(timeout.Token)); });
        }
        else
        {
            var started = await BusinessCase.Check(await buyer.PostAsJsonAsync("/api/ai/valuation/estimate/async", new { phoneNumber = "0951234567" }), "POST /api/ai/valuation/estimate/async", "validBusiness", 202);
            var id = started.GetProperty("jobId").GetGuid();
            var stream = await buyer.GetAsync($"/api/ai/valuation/jobs/{id}/stream", timeout.Token);
            await BusinessCase.Check(stream, "GET /api/ai/valuation/jobs/{jobId}/stream", "validBusiness", 200, async _ => Assert.Contains("event: completed\n", await stream.Content.ReadAsStringAsync(timeout.Token)));
            await BusinessCase.Check(await buyer.GetAsync($"/api/ai/valuation/jobs/{id}"), "GET /api/ai/valuation/jobs/{jobId}", "validBusiness", 200, b => { Assert.Equal("COMPLETED", b.GetProperty("data").GetProperty("status").GetString()); return Task.CompletedTask; });
            await BusinessCase.Check(await outsider.GetAsync($"/api/ai/valuation/jobs/{id}"), "GET /api/ai/valuation/jobs/{jobId}", "ownership", 403);
        }
    }

    [Fact]
    public async Task McpJsonRpc_DiscoveryAndInvalidMethod_UsesProtocolError()
    {
        using var client = host.Client();
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/ai/consultant/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" }), "POST /api/ai/consultant/mcp", "validBusiness", 200, b => { Assert.True(b.TryGetProperty("result", out _)); Assert.False(b.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null); return Task.CompletedTask; }, envelope: false);
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/ai/consultant/mcp", new { jsonrpc = "2.0", id = 2, method = "not/a/method" }), "POST /api/ai/consultant/mcp", "invalidBusiness", 200, b => { Assert.Equal(-32601, b.GetProperty("error").GetProperty("code").GetInt32()); return Task.CompletedTask; }, envelope: false);
    }

    [Fact]
    public async Task ValuationJobStream_RejectsAnotherAccountsJob()
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var started = await buyer.PostAsJsonAsync("/api/ai/valuation/estimate/async", new { phoneNumber = "0951234567" });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, started.StatusCode);
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("jobId").GetGuid();
        await BusinessCase.Check(await outsider.GetAsync($"/api/ai/valuation/jobs/{id}/stream", timeout.Token), "GET /api/ai/valuation/jobs/{jobId}/stream", "ownership", 403);
    }

    [Fact]
    public async Task ChatStream_RejectsAnotherAccountsSession()
    {
        using var buyer = await host.Login("buyer"); using var outsider = await host.Login("outsider");
        var response = await buyer.PostAsJsonAsync("/api/ai/consultant/chat", new { message = "Tìm SIM đầu 095" });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("sessionId").GetGuid();
        await BusinessCase.Check(await outsider.PostAsJsonAsync("/api/ai/consultant/chat/stream", new { sessionId = id, message = "Read foreign session" }), "POST /api/ai/consultant/chat/stream", "ownership", 403);
    }

    [Fact]
    public async Task Benchmark_PersistsEvaluationResults()
    {
        using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.PostAsync("/api/ai/consultant/eval/run", null), "POST /api/ai/consultant/eval/run", "validBusiness", 200, async _ => {
            using var scope = host.Services.CreateScope(); Assert.True(await scope.ServiceProvider.GetRequiredService<TrustSimDbContext>().AiEvaluationResults.AnyAsync()); });
    }

    [Fact]
    public async Task Mcp_GuestCannotInvokeAuthenticatedToolByGuessingItsName()
    {
        using var admin = await host.Login("admin"); using var guest = host.Client();
        var all = (await admin.GetFromJsonAsync<JsonElement>("/api/ai/consultant/mcp/tools")).GetProperty("data");
        var allowed = (await guest.GetFromJsonAsync<JsonElement>("/api/ai/consultant/mcp/tools")).GetProperty("data").EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToHashSet();
        var restricted = all.EnumerateArray().Select(x => x.GetProperty("name").GetString()).First(x => !allowed.Contains(x));
        await BusinessCase.Check(await guest.PostAsJsonAsync("/api/ai/consultant/mcp", new { jsonrpc = "2.0", id = 9, method = "tools/call", @params = new { name = restricted, arguments = new { userId = host.Users["outsider"] } } }), "POST /api/ai/consultant/mcp", "ownership", 200, b => { Assert.Equal(-32001, b.GetProperty("error").GetProperty("code").GetInt32()); return Task.CompletedTask; }, envelope: false);
    }
}
