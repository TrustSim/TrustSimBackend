using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class DocumentBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task DocumentCrud_ValidInvalidAndSoftDelete()
    {
        using var admin = await host.Login("admin");
        await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Documents", new { documentName = "", linkUrl = "bad" }), "POST /api/Documents", "invalidBusiness", 400);
        var created = await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Documents", new { documentName = "Synthetic terms " + Guid.NewGuid(), linkUrl = "https://storage.apitests.invalid/terms.md" }), "POST /api/Documents", "validBusiness", 201); var id = created.GetProperty("id").GetGuid();
        await BusinessCase.Check(await admin.GetAsync($"/api/Documents/{id}"), "GET /api/Documents/{id}", "validBusiness", 200);
        await BusinessCase.Check(await admin.GetAsync($"/api/Documents/{Guid.NewGuid()}"), "GET /api/Documents/{id}", "invalidBusiness", 404);
        await BusinessCase.Check(await admin.PutAsJsonAsync($"/api/Documents/{id}", new { documentName = "", linkUrl = "bad" }), "PUT /api/Documents/{id}", "invalidBusiness", 400);
        await BusinessCase.Check(await admin.PutAsJsonAsync($"/api/Documents/{id}", new { documentName = "Updated synthetic terms", linkUrl = "https://storage.apitests.invalid/new.md" }), "PUT /api/Documents/{id}", "validBusiness", 200);
        await BusinessCase.Check(await admin.DeleteAsync($"/api/Documents/{id}"), "DELETE /api/Documents/{id}", "validBusiness", 200, async _ => Assert.Equal(System.Net.HttpStatusCode.NotFound, (await admin.GetAsync($"/api/Documents/{id}")).StatusCode));
        await BusinessCase.Check(await admin.DeleteAsync($"/api/Documents/{Guid.NewGuid()}"), "DELETE /api/Documents/{id}", "invalidBusiness", 404);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ingestion_UploadAndUrl_TracksTerminalState(bool upload)
    {
        using var admin = await host.Login("admin"); const string text = "Synthetic SIM market research. Price depends on carrier, number pattern and actual transaction evidence.";
        System.Text.Json.JsonElement created;
        if (upload)
        {
            using var empty = new MultipartFormDataContent(); await BusinessCase.Check(await admin.PostAsync("/api/Documents/ai/upload", empty), "POST /api/Documents/ai/upload", "invalidBusiness", 400);
            using var form = new MultipartFormDataContent(); form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(text)), "File", "synthetic.md"); form.Add(new StringContent("Synthetic markdown document"), "DocumentName");
            created = await BusinessCase.Check(await admin.PostAsync("/api/Documents/ai/upload", form), "POST /api/Documents/ai/upload", "validBusiness", 202);
        }
        else
        {
            await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Documents/ai/ingest", new { documentName = "", linkUrl = "bad" }), "POST /api/Documents/ai/ingest", "invalidBusiness", 400);
            var url = await host.Storage.UploadImageBytesAsync(Encoding.UTF8.GetBytes(text), "research.md", "documents", "text/plain");
            created = await BusinessCase.Check(await admin.PostAsJsonAsync("/api/Documents/ai/ingest", new { documentName = "Synthetic url document", linkUrl = url, documentType = "MARKET_RESEARCH" }), "POST /api/Documents/ai/ingest", "validBusiness", 202);
        }
        var id = created.GetProperty("documentId").GetGuid(); var until = DateTime.UtcNow.AddSeconds(12);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        while (DateTime.UtcNow < until)
        {
            var state = await db.Documents.Where(x => x.Id == id).Select(x => x.Status).SingleAsync();
            if (state.ToString() is "INDEXED" or "FAILED") break;
            await Task.Delay(50);
        }
        await BusinessCase.Check(await admin.GetAsync($"/api/Documents/ai/{id}/status"), "GET /api/Documents/ai/{id}/status", "validBusiness", 200, b => { var data = b.GetProperty("data"); Assert.True(data.GetProperty("status").GetString() == "INDEXED", $"DOC-INGEST: {data.GetProperty("status").GetString()}; {data.GetProperty("errorMessage").GetString()}"); return Task.CompletedTask; });
        await BusinessCase.Check(await admin.GetAsync($"/api/Documents/ai/{Guid.NewGuid()}/status"), "GET /api/Documents/ai/{id}/status", "invalidBusiness", 404);
    }

    [Fact]
    public async Task PdfFontAudit_ParsesActualGeneratedContract_RejectsEmpty()
    {
        var graph = await DomainGraph.Create(host); using var admin = await host.Login("admin");
        using var empty = new MultipartFormDataContent(); await BusinessCase.Check(await admin.PostAsync("/api/Documents/pdf/verify-fonts", empty), "POST /api/Documents/pdf/verify-fonts", "invalidBusiness", 400);
        using var scope = host.Services.CreateScope(); var pdf = await scope.ServiceProvider.GetRequiredService<IPdfContractService>().GenerateRawPdfBytesAsync(graph.TradeId, false);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4)); using var form = new MultipartFormDataContent(); form.Add(new ByteArrayContent(pdf), "file", "contract.pdf");
        await BusinessCase.Check(await admin.PostAsync("/api/Documents/pdf/verify-fonts", form), "POST /api/Documents/pdf/verify-fonts", "validBusiness", 200);
    }
}
