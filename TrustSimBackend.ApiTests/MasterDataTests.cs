using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class MasterDataTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task CarrierImport_ValidTemplatePersistsRows_AndDuplicateRowsAreReported()
    {
        using var client = await host.Login("admin");
        var bytes = await client.GetByteArrayAsync("/api/Carriers/import-template");
        async Task<JsonElement> Import()
        {
            using var form = new MultipartFormDataContent(); form.Add(new ByteArrayContent(bytes), "File", "carriers.xlsx");
            var response = await client.PostAsync("/api/Carriers/import", form);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
                var persisted = await db.SimCarriers.CountAsync(x => x.CarrierCode == "VIETTEL" || x.CarrierCode == "VINAPHONE");
                Assert.Fail($"Valid template import returned {(int)response.StatusCode}; sample rows persisted={persisted}: {await response.Content.ReadAsStringAsync()}");
            }
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        }
        var first = await Import(); Assert.Equal(2, first.GetProperty("successCount").GetInt32());
        var second = await Import(); Assert.Equal(0, second.GetProperty("successCount").GetInt32());
        Assert.Equal(2, second.GetProperty("failedCount").GetInt32());
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        Assert.Equal(2, await db.SimCarriers.CountAsync(x => x.CarrierCode == "VIETTEL" || x.CarrierCode == "VINAPHONE"));
    }

    [Fact]
    public async Task CarrierCrud_RejectsInvalidAndDuplicateCode_UsesRouteId_AndSoftDeletes()
    {
        using var client = await host.Login("admin");
        await BusinessCase.Check(await client.PostAsJsonAsync("/api/Carriers", new { carrierName = "", carrierCode = "" }), "POST /api/Carriers", "invalidBusiness", 400);
        var code = "T" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var payload = new { carrierName = "HTTP Test Carrier", carrierCode = code };
        var created = await client.PostAsJsonAsync("/api/Carriers", payload);
        await BusinessCase.Check(created, "POST /api/Carriers", "validBusiness", 200);
        var data = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        var id = data.GetProperty("id").GetGuid();
        Assert.Equal(code.ToUpperInvariant(), data.GetProperty("carrierCode").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/Carriers", payload)).StatusCode);
        await BusinessCase.Check(await client.PutAsJsonAsync($"/api/Carriers/{id}", new { id = Guid.NewGuid(), carrierName = "Renamed" }), "PUT /api/Carriers/{id}", "validBusiness", 200);
        await BusinessCase.Check(await client.GetAsync($"/api/Carriers/{id}"), "GET /api/Carriers/{id}", "validBusiness", 200);
        var updated = (await client.GetFromJsonAsync<JsonElement>($"/api/Carriers/{id}")).GetProperty("data");
        Assert.Equal("Renamed", updated.GetProperty("carrierName").GetString());
        await BusinessCase.Check(await client.DeleteAsync($"/api/Carriers/{id}"), "DELETE /api/Carriers/{id}", "validBusiness", 200);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Carriers/{id}")).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        Assert.True((await db.SimCarriers.IgnoreQueryFilters().SingleAsync(x => x.Id == id)).IsDeleted);
    }

    [Theory]
    [InlineData("Carriers")]
    [InlineData("Categories")]
    [InlineData("PhonePrefixes")]
    [InlineData("FormatRhythms")]
    public async Task ExcelTemplatesAndExport_AreValidWorkbooks(string resource)
    {
        using var client = await host.Login("admin");
        foreach (var action in new[] { "import-template", "export" })
        {
            var response = await client.GetAsync($"/api/{resource}/{action}");
            await BusinessCase.Workbook(response, $"GET /api/{resource}/{action}");
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType?.MediaType);
            using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
            Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
        }
    }

    [Theory]
    [InlineData("Carriers")]
    [InlineData("Categories")]
    [InlineData("PhonePrefixes")]
    [InlineData("FormatRhythms")]
    [InlineData("Sims")]
    public async Task Import_CorruptWorkbookMustReturnClientError(string resource)
    {
        using var client = await host.Login("admin");
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("not a workbook")), "File", "broken.xlsx");
        var response = await client.PostAsync($"/api/{resource}/import", form);
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType,
            $"INPUT-IMPORT {resource}: corrupt workbook returned {(int)response.StatusCode}");
    }
}
