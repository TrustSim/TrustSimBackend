using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class ImportBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Theory]
    [InlineData("Carriers")]
    [InlineData("Categories")]
    [InlineData("PhonePrefixes")]
    [InlineData("FormatRhythms")]
    [InlineData("Sims")]
    public async Task Import_ValidWorkbookAndEmptyFile(string resource)
    {
        using var admin = await host.Login("admin"); using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>(); var excel = scope.ServiceProvider.GetRequiredService<IExcelService>();
        var code = "NET" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(); var carrier = new SimCarrier { Id = Guid.NewGuid(), CarrierCode = code, CarrierName = "Import Test Network" };
        if (resource is "PhonePrefixes" or "Sims") { db.SimCarriers.Add(carrier); await db.SaveChangesAsync(); }
        if (resource == "Sims") { db.PhonePrefixes.Add(new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "095", SimCarrierId = carrier.Id }); db.FormatRhythms.Add(new FormatRhythm { Id = Guid.NewGuid(), FormatRhythmName = code, Value = "3.3.4", Description = "Import test" }); await db.SaveChangesAsync(); }
        var phone = "095" + Random.Shared.Next(1000000, 9999999);
        var bytes = resource switch {
            "Carriers" => await excel.WriteExcelAsync(new[] { new { CarrierName = "Imported test network", CarrierCode = code } }),
            "Categories" => await excel.WriteExcelAsync(new[] { new { CategoryName = "Imported test category", CategoryCode = code, Description = "Synthetic", ValuationMultiplier = 1.1 } }),
            "PhonePrefixes" => await excel.WriteExcelAsync(new[] { new { PrefixValue = "0888", CarrierCode = code } }),
            "FormatRhythms" => await excel.WriteExcelAsync(new[] { new { FormatRhythmName = code, Value = "3.3.4", Description = "Synthetic" } }),
            _ => await excel.WriteExcelAsync(new[] { new { PhoneNumber = phone, CarrierCode = code, FormatRhythmName = code } })
        };
        using var empty = new MultipartFormDataContent(); empty.Add(new ByteArrayContent([]), "File", "empty.xlsx");
        await BusinessCase.Check(await admin.PostAsync($"/api/{resource}/import", empty), $"POST /api/{resource}/import", "invalidBusiness", 400);
        using var form = new MultipartFormDataContent(); form.Add(new ByteArrayContent(bytes), "File", "valid.xlsx");
        await BusinessCase.Check(await admin.PostAsync($"/api/{resource}/import", form), $"POST /api/{resource}/import", "validBusiness", 200, b => { Assert.Equal(1, b.GetProperty("data").GetProperty("successCount").GetInt32()); return Task.CompletedTask; });
    }
}
