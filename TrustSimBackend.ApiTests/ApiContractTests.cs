using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class ApiContractTests(ApiHost host) : IClassFixture<ApiHost>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Guid Missing = Guid.Parse("df0368ad-2543-4e84-bfe3-95771a752acb");
    private string ReportPath(string name) {
        var folder = Environment.GetEnvironmentVariable("TRUSTSIM_API_REPORT_DIR") ?? Path.Combine(AppContext.BaseDirectory, "reports");
        Directory.CreateDirectory(folder); return Path.Combine(folder, name);
    }
    private sealed record Row(string Id, string Method, string Route, string Path, string Controller, string Action, bool Protected, string[] Roles, bool Multipart, bool JsonBody, string[] Inputs);
    private List<Row> Inventory() => host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
        .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() != null)
        .SelectMany(e => {
            var a = e.Metadata.GetMetadata<ControllerActionDescriptor>()!;
            var auth = e.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var protect = auth.Count > 0 && e.Metadata.GetMetadata<IAllowAnonymous>() == null;
            var template = e.RoutePattern.RawText!;
            var path = template;
            foreach (var parameter in e.RoutePattern.Parameters) {
                var value = parameter.Name == "operation" ? "claim" : parameter.ParameterPolicies.Any(p => p.Content == "int" || p.Content == "long") ? "1" : Missing.ToString();
                path = Regex.Replace(path, "\\{" + Regex.Escape(parameter.Name) + @"[^}]*\}", value);
            }
            var multipart = e.Metadata.GetMetadata<ConsumesAttribute>()?.ContentTypes.Contains("multipart/form-data") == true;
            var body = a.Parameters.Any(p => p.BindingInfo?.BindingSource?.Id == "Body");
            var operations = e.RoutePattern.Parameters.Any(p => p.Name == "operation")
                ? new[] { "claim", "reassign", "unassign", "priority", "notes" } : new[] { "" };
            return operations.SelectMany(operation => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(method => {
                var concretePath = operation.Length > 0 ? path[..path.LastIndexOf("claim", StringComparison.Ordinal)] + operation : path;
                var id = method + " /" + template + (operation.Length > 0 ? " [operation=" + operation + "]" : "");
                return new Row(id, method, template, "/" + concretePath.TrimStart('/'), a.ControllerName, a.ActionName, protect, auth.SelectMany(x => (x.Roles ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray(), multipart, body,
                    a.Parameters.Where(p => p.ParameterType != typeof(CancellationToken)).Select(p => p.Name + ":" + p.ParameterType.Name + ":" + p.BindingInfo?.BindingSource?.Id).ToArray());
            }));
        }).OrderBy(x => x.Id).ToList();

    [Fact]
    public async Task RuntimeInventory_AnonymousAndWrongRoleAreDenied_OnEveryProtectedEndpoint()
    {
        var rows = Inventory(); Assert.True(rows.Count >= 234);
        await File.WriteAllTextAsync(ReportPath("endpoints.json"), JsonSerializer.Serialize(rows, JsonOptions));
        var results = new List<object>(); var errors = new List<string>();
        using var anonymous = host.Client(); using var buyer = await host.Login("buyer");
        foreach (var row in rows) {
            var modes = row.Protected ? row.Roles.Length > 0 && !row.Roles.Contains("USER") ? new[] { "anonymous", "wrong-role" } : new[] { "anonymous" } : Array.Empty<string>();
            foreach (var mode in modes) {
                using var request = new HttpRequestMessage(new HttpMethod(row.Method), row.Path);
                if (row.Method != "GET") request.Content = row.Multipart ? new MultipartFormDataContent() : new StringContent("{}", Encoding.UTF8, "application/json");
                using var response = await (mode == "anonymous" ? anonymous : buyer).SendAsync(request);
                var expected = mode == "anonymous" ? 401 : 403;
                results.Add(new { endpoint = row.Id, caseId = mode, expected, actual = (int)response.StatusCode, passed = (int)response.StatusCode == expected });
                if ((int)response.StatusCode != expected) errors.Add($"{row.Id} {mode}: expected {expected}, actual {(int)response.StatusCode}");
            }
        }
        await File.WriteAllTextAsync(ReportPath("security-results.json"), JsonSerializer.Serialize(results, JsonOptions));
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    [Fact]
    public async Task InvalidTransport_MalformedJson_DoesNotSucceedOrReturn500()
    {
        var rows = Inventory(); using var admin = await host.Login("admin");
        var results = new List<object>(); var errors = new List<string>();
        foreach (var row in rows) {
            // This sweep checks invalid transport/input, not semantic valid coverage.
            if (row.Method == "GET" || !row.JsonBody || row.Multipart) continue;
            if (row.Controller == "Auth" && row.Action.Contains("Logout", StringComparison.OrdinalIgnoreCase)) continue;
            using var request = new HttpRequestMessage(new HttpMethod(row.Method), row.Path) { Content = new StringContent("{", Encoding.UTF8, "application/json") };
            using var response = await admin.SendAsync(request);
            var code = (int)response.StatusCode;
            var passed = code is 400 or 404 or 405 or 415 or 401 or 403 or 409;
            results.Add(new { endpoint = row.Id, caseId = "malformed-json", actual = code, passed, valid = "NOT_IMPLEMENTED" });
            if (!passed) errors.Add($"{row.Id}: malformed JSON returned {code}");
        }
        await File.WriteAllTextAsync(ReportPath("invalid-results.json"), JsonSerializer.Serialize(results, JsonOptions));
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    [Fact]
    public async Task Login_Pin_Eligibility_Logout_UseRealMiddlewareAndDatabase()
    {
        using var client = await host.Login("buyer");
        var status = await client.GetAsync("/api/Users/me/signing-eligibility"); Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var data = (await status.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.False(data.GetProperty("hasPin").GetBoolean()); Assert.False(data.GetProperty("canParticipateInAuction").GetBoolean());
        var invalid = await client.PostAsJsonAsync("/api/Users/me/pin/setup", new { pin = "abc" }); Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var setup = await client.PostAsJsonAsync("/api/Users/me/pin/setup", new { pin = "583916" }); Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/Users/me/pin/verify", new { pin = "583916" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/Users/me/pin/verify", new { pin = "000000" })).StatusCode);
        var next = (await client.GetFromJsonAsync<JsonElement>("/api/Users/me/signing-eligibility")).GetProperty("data");
        Assert.True(next.GetProperty("hasPin").GetBoolean()); Assert.False(next.GetProperty("canParticipateInAuction").GetBoolean());
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var user = await db.UserAccounts.SingleAsync(x => x.Id == host.Users["buyer"]);
        Assert.NotEqual("583916", user.TransactionPinHash); Assert.False(string.IsNullOrWhiteSpace(user.TransactionPinHash));
        var logout = await client.PostAsJsonAsync("/api/Auth/logout", new { }); Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/Users/me/signing-eligibility")).StatusCode);
    }

    [Fact]
    public async Task AuctionAlertCrud_ValidInvalidOwnershipAndVersion()
    {
        using var a = await host.Login("seller"); using var b = await host.Login("outsider");
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/AuctionAlerts", new { name = "Too broad" })).StatusCode);
        var create = await a.PostAsJsonAsync("/api/AuctionAlerts", new { name = "My alert", auctionType = "ENGLISH", minPrice = 100, maxPrice = 200, userId = host.Users["outsider"], isEnabled = true });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var data = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data"); var id = data.GetProperty("id").GetGuid();
        Assert.Equal(host.Users["seller"], data.GetProperty("userId").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=1")).StatusCode);
        var update = await a.PutAsJsonAsync($"/api/AuctionAlerts/{id}", new { name = "Changed", auctionType = "ENGLISH", minPrice = 100, maxPrice = 200, expectedVersion = 1, isEnabled = false });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await a.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=2")).StatusCode);
    }

    [Fact]
    public async Task Cors_UntrustedOriginMustNotReceiveCredentialedAccess()
    {
        using var client = host.Client(); using var request = new HttpRequestMessage(HttpMethod.Options, "/api/Users/me/signing-eligibility");
        request.Headers.Add("Origin", "https://attacker.invalid"); request.Headers.Add("Access-Control-Request-Method", "GET");
        var response = await client.SendAsync(request);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"), "SEC-CORS: Untrusted origin received Access-Control-Allow-Origin with credentials.");
    }

    [Theory]
    [InlineData("/api/Carriers")]
    [InlineData("/api/Categories")]
    [InlineData("/api/PhonePrefixes")]
    [InlineData("/api/FormatRhythms")]
    [InlineData("/api/Auctions")]
    [InlineData("/api/Notifications")]
    [InlineData("/api/Notifications/unread-count")]
    [InlineData("/api/Users/me/signatures")]
    [InlineData("/api/Users/me/pin/status")]
    [InlineData("/api/TradeTransactions")]
    [InlineData("/api/Chat/conversations")]
    public async Task ValidListRequests_RespectResponseContract(string path)
    {
        using var client = await host.Login("outsider");
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("success").GetBoolean());
        Assert.True(body.TryGetProperty("data", out _));
    }

    [Theory]
    [InlineData("/api/Users/me/signing-eligibility")]
    [InlineData("/api/Wallets/me")]
    [InlineData("/api/AuctionAlerts")]
    public async Task CookieAuthentication_RealLoginTokenWorks(string path)
    {
        using var login = await host.Login("outsider");
        using var cookie = host.Client();
        cookie.DefaultRequestHeaders.Add("Cookie", "accessToken=" + login.DefaultRequestHeaders.Authorization!.Parameter);
        Assert.Equal(HttpStatusCode.OK, (await cookie.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task MalformedAndExpiredJwtAreRejected()
    {
        using var client = host.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", "bad.token.value");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/Users/me/signing-eligibility")).StatusCode);
        using var login = await host.Login("outsider");
        var raw = login.DefaultRequestHeaders.Authorization!.Parameter!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", raw[..^10] + "1234567890");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/Users/me/signing-eligibility")).StatusCode);
        var now = DateTime.UtcNow;
        var expired = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
            issuer: "TrustSimApiTests", audience: "TrustSimApiTests",
            claims: new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, host.Users["outsider"].ToString()) },
            notBefore: now.AddHours(-2), expires: now.AddHours(-1),
            signingCredentials: new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(Encoding.UTF8.GetBytes(ApiHost.JwtSecret)),
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(expired));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/Users/me/signing-eligibility")).StatusCode);
    }

    [Fact]
    public async Task ExistingTokenCannotKeepAdminPrivilegesAfterDatabaseRoleChanged()
    {
        using var admin = await host.Login("admin");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var user = await db.UserAccounts.SingleAsync(x => x.Id == host.Users["admin"]);
        var before = user.Role;
        try {
            user.Role = TrustSimBackend.Domain.Enums.UserRole.USER; await db.SaveChangesAsync();
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/Users/admin?pageIndex=1&pageSize=10")).StatusCode);
        } finally { user.Role = before; await db.SaveChangesAsync(); }
    }

    [Fact]
    public async Task DisabledAccountCannotKeepUsingExistingAccessToken()
    {
        using var client = await host.Login("seller");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var user = await db.UserAccounts.SingleAsync(x => x.Id == host.Users["seller"]);
        try {
            user.IsActive = false; await db.SaveChangesAsync();
            var response = await client.GetAsync("/api/Users/me/signing-eligibility");
            Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, "AUTH-ACCOUNT: disabled account still used its access token.");
        } finally { user.IsActive = true; await db.SaveChangesAsync(); }
    }

    [Fact]
    public async Task AdminLocksAccount_ExistingTokenMustBeRejectedImmediately()
    {
        using var client = await host.Login("seller"); using var admin = await host.Login("admin");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var user = await db.UserAccounts.SingleAsync(x => x.Id == host.Users["seller"]);
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsync($"/api/Users/admin/{user.Id}/status?isActive=false", null)).StatusCode);
            var response = await client.GetAsync("/api/Notifications");
            Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                $"AUTH-ACCOUNT: admin-locked account returned {(int)response.StatusCode} for existing token.");
        }
        finally { user.IsDeleted = false; db.Entry(user).Property(x => x.IsDeleted).IsModified = true; await db.SaveChangesAsync(); }
    }

    [Fact]
    public async Task MigrationBaseline_MustExistForRealUpgradeTests()
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        var migrations = db.Database.GetMigrations().ToArray();
        await File.WriteAllTextAsync(ReportPath("migrations.json"), JsonSerializer.Serialize(migrations));
        Assert.True(migrations.Length > 0, "MIGRATION_GATE: No migrations registered; cannot test empty-database install or upgrade.");
    }
}
