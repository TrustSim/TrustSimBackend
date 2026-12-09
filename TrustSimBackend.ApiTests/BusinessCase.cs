using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace TrustSimBackend.ApiTests;

/// <summary>Only records assertions actually executed; setup requests do not imply coverage.</summary>
internal static class BusinessCase
{
    public static async Task<JsonElement> Check(HttpResponseMessage response, string endpoint, string dimension,
        int expected, Func<JsonElement, Task>? verify = null, [CallerMemberName] string scenario = "", bool envelope = true)
    {
        var passed = false;
        try
        {
            var content = await response.Content.ReadAsStringAsync();
            JsonElement body = default;
            if (response.Content.Headers.ContentType?.MediaType?.Contains("json") == true)
            {
                body = JsonSerializer.Deserialize<JsonElement>(content);
            }
            var diagnostic = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("message", out var message) ? message.GetString() : null;
            Assert.True(expected == (int)response.StatusCode, $"{endpoint} expected {expected}, actual {(int)response.StatusCode}; {diagnostic}");
            if (envelope && body.ValueKind == JsonValueKind.Object)
            {
                if (body.TryGetProperty("success", out var success)) Assert.Equal(expected < 400, success.GetBoolean());
                else if (expected >= 400) Assert.True(body.TryGetProperty("status", out _));
                else Assert.Fail("Success response did not use the API envelope.");
            }
            if (verify != null) await verify(body);
            passed = true;
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("data", out var data) ? data : body;
        }
        finally
        {
            var directory = Environment.GetEnvironmentVariable("TRUSTSIM_API_REPORT_DIR") ?? Path.Combine(AppContext.BaseDirectory, "reports");
            directory = Path.Combine(directory, "business-cases"); Directory.CreateDirectory(directory);
            foreach (var obligation in dimension.Split('|'))
                await File.WriteAllTextAsync(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"),
                    JsonSerializer.Serialize(new { endpoint, dimension = obligation, scenario, expected, actual = (int)response.StatusCode, passed,
                        stateAssertion = verify != null, level = "HTTP_REAL_PIPELINE", provider = "ISOLATED_OR_STUBBED" }));
        }
    }

    public static async Task Workbook(HttpResponseMessage response, string endpoint, [CallerMemberName] string scenario = "")
    {
        await Check(response, endpoint, "validBusiness", 200, async _ => {
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType?.MediaType);
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
            Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
        }, scenario);
    }
}
