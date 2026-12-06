using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public sealed class ApiHost : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Password = "Test-only-Password123!";
    public const string JwtSecret = "TrustSim-ApiTests-Isolated-Only-Secret-Key-Longer-Than-64-Characters!";
    private readonly Dictionary<string, string?> originalEnvironment = new();
    public readonly Dictionary<string, Guid> Users = new();
    public TestMailBox Mail { get; } = new();
    public TestStorage Storage { get; } = new();
    public TestHsm Hsm { get; } = new();
    public TestVision Vision { get; } = new();
    public TestSmartCa SmartCa { get; } = new();
    public SnapshotReadGate SnapshotGate { get; } = new();
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> SmsCodes = new();
    public string DatabaseName { get; } = "trustsim_apitests_" + Guid.NewGuid().ToString("N");
    private string Connection => new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION") ?? throw new InvalidOperationException("Test PostgreSQL connection required")) { Database = DatabaseName }.ConnectionString;
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("ApiTesting");
        builder.ConfigureLogging(logging => logging.AddFilter("TrustSimBackend.Infrastructure.Services.OtpService", LogLevel.Warning));
        builder.ConfigureTestServices(services => {
            var snapshotDescriptor = services.Last(x => x.ServiceType == typeof(ISmartCaSessionStore));
            services.RemoveAll<ISmartCaSessionStore>();
            services.AddSingleton<ISmartCaSessionStore>(sp => {
                var target = (ISmartCaSessionStore)(snapshotDescriptor.ImplementationInstance ?? snapshotDescriptor.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, snapshotDescriptor.ImplementationType!));
                var proxy = System.Reflection.DispatchProxy.Create<ISmartCaSessionStore, SnapshotBarrierProxy>();
                ((SnapshotBarrierProxy)(object)proxy).Target = target; ((SnapshotBarrierProxy)(object)proxy).Gate = SnapshotGate; return proxy;
            });
            services.RemoveAll<IHostedService>(); // workers are exercised explicitly in the existing worker suites
            services.RemoveAll<IEmailService>(); services.AddSingleton<IEmailService>(Mail);
            services.RemoveAll<ICloudStorageService>(); services.AddSingleton<ICloudStorageService>(Storage);
            services.RemoveAll<ISoftHsmClient>(); services.AddSingleton<ISoftHsmClient>(Hsm);
            services.RemoveAll<IFinancialSigningService>(); services.AddSingleton<IFinancialSigningService>(Hsm);
            services.RemoveAll<IAwsRekognitionService>(); services.AddSingleton<IAwsRekognitionService>(Vision);
            services.RemoveAll<IGoogleVisionService>(); services.AddSingleton<IGoogleVisionService>(Vision);
            var sms = new Mock<ISpeedSmsService>();
            sms.Setup(x => x.SendOtpSmsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string phone, string code, CancellationToken _) => SmsCodes[phone] = code)
                .ReturnsAsync(new TrustSimBackend.Application.Common.Models.SpeedSmsSendResponse { Status = "success" });
            services.RemoveAll<ISpeedSmsService>(); services.AddSingleton(sms.Object);
            var telco = new Mock<ITelcoVerificationService>();
            telco.Setup(x => x.VerifyOwnershipAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string carrier, string phone, string identity, string name, CancellationToken _) => Task.FromResult(TelcoVerificationResult.Success(carrier, phone, identity, name, "SYNTHETIC-TELCO-REFERENCE")));
            services.RemoveAll<ITelcoVerificationService>(); services.AddSingleton(telco.Object);
            services.RemoveAll<ISmartCaService>(); services.AddSingleton<ISmartCaService>(SmartCa);
            services.Configure<TrustSimBackend.Application.Common.Models.SmartCaSettings>(o => { o.SpId = "ISOLATED-TEST-SP"; o.SpPassword = "isolated-test-only"; o.WebhookSecret = "isolated-webhook-test-only"; });
            services.Configure<TrustSimBackend.Application.Common.Models.SePaySettings>(o => {
                o.WebhookToken = "isolated-sepay-test-key"; o.ApiKey = "isolated-sepay-test-key";
                o.PaymentPrefix = "TS"; o.BankName = "TEST_BANK"; o.AccountNumber = "0000000000";
            });
            // The agent owns a static HttpClient outside IHttpClientFactory: force its supported offline mode.
            services.Configure<TrustSimBackend.Application.Common.Models.GeminiSettings>(o => { o.ApiKey = ""; });
            var market = new Mock<IExternalSimMarketSearchService>();
            market.Setup(x => x.SearchMarketPricesAsync(It.IsAny<TrustSimBackend.Application.Common.Models.SimExtractedFeatures>(), It.IsAny<TrustSimBackend.Application.Common.Models.SimMathValuationResult>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TrustSimBackend.Application.Common.Models.ExternalMarketReferenceResult());
            market.Setup(x => x.SearchWebAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TrustSimBackend.Application.Common.Models.WebSearchResponseDto());
            services.RemoveAll<IExternalSimMarketSearchService>(); services.AddSingleton(market.Object);
            var embeddings = new Mock<IGeminiEmbeddingService>();
            // Match the checked-in Gemini configuration and PostgreSQL vector(2048) column.
            embeddings.Setup(x => x.GetEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((ReadOnlyMemory<float>?)new float[2048]);
            embeddings.Setup(x => x.GetEmbeddingsBatchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns((IReadOnlyList<string> texts, CancellationToken _) => Task.FromResult<IReadOnlyList<ReadOnlyMemory<float>>>(texts.Select(t => (ReadOnlyMemory<float>)new float[2048]).ToArray()));
            services.RemoveAll<IGeminiEmbeddingService>(); services.AddSingleton(embeddings.Object);
            services.AddHttpClient().ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => new DenyExternalHttp(Storage)));
        });
    }
    public async Task InitializeAsync()
    {
        var original = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION") ?? "");
        if (original.Host is not ("127.0.0.1" or "localhost") || original.Database?.StartsWith("trustsim_apitests_", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Only explicitly named loopback test databases are accepted.");
        await using (var c = new NpgsqlConnection(original.ConnectionString)) {
            await c.OpenAsync(); await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{DatabaseName}\"", c); await cmd.ExecuteNonQueryAsync();
        }
        foreach (var name in new[] { "TRUSTSIM_API_TEST_MODE", "ASPNETCORE_ENVIRONMENT", "ConnectionStrings__DefaultConnection", "ConnectionStrings__Redis", "JwtSettings__SecretKey", "JwtSettings__Issuer", "JwtSettings__Audience", "Gemini__ApiKey" })
            originalEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable("TRUSTSIM_API_TEST_MODE", "isolated");
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "ApiTesting");
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", Connection);
        Environment.SetEnvironmentVariable("ConnectionStrings__Redis", Environment.GetEnvironmentVariable("TRUSTSIM_TEST_REDIS_CONNECTION") ?? "127.0.0.1:56442");
        Environment.SetEnvironmentVariable("JwtSettings__SecretKey", JwtSecret);
        Environment.SetEnvironmentVariable("JwtSettings__Issuer", "TrustSimApiTests");
        Environment.SetEnvironmentVariable("JwtSettings__Audience", "TrustSimApiTests");
        Environment.SetEnvironmentVariable("Gemini__ApiKey", "test-only-not-real");
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        // Explicit schema fixture; migration coverage is a separate gate, never claimed here.
        await db.Database.EnsureCreatedAsync();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<UserAccount>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in new[] { "USER", "ADMIN", "CONSULTANT" })
            if (!await roles.RoleExistsAsync(role))
            {
                var result = await roles.CreateAsync(new IdentityRole<Guid>(role));
                if (!result.Succeeded) throw new InvalidOperationException("Role fixture failed");
            }
        foreach (var (name, role) in new[] { ("buyer", UserRole.USER), ("seller", UserRole.USER), ("outsider", UserRole.USER), ("admin", UserRole.ADMIN), ("consultant", UserRole.CONSULTANT) }) {
            var id = Guid.NewGuid(); Users[name] = id;
            var user = new UserAccount { Id = id, UserName = name, Email = name + "@apitests.invalid", Role = role, IsActive = true, EmailConfirmed = true, LockoutEnabled = true,
                UserProfile = new UserProfile { FullName = "Test " + name, Email = name + "@apitests.invalid", PhoneNumber = "", IdentityNumber = "" } };
            var result = await manager.CreateAsync(user, Password);
            if (!result.Succeeded) throw new InvalidOperationException(string.Join(";", result.Errors.Select(x => x.Description)));
            db.Wallets.Add(new TrustSimBackend.Domain.Entities.Financial.Wallet { UserAccountId = id, WalletStatus = WalletStatus.ACTIVE });
            await db.SaveChangesAsync();
        }
    }
    public HttpClient Client() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
    public async Task<HttpClient> Login(string name)
    {
        var client = Client(); var response = await client.PostAsJsonAsync("/api/Auth/login", new { userNameOrEmail = name, password = Password });
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"Login fixture failed: {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", body.GetProperty("data").GetProperty("token").GetString());
        return client;
    }
    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        var source = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        await using var c = new NpgsqlConnection(source); await c.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", c); await drop.ExecuteNonQueryAsync();
        foreach (var pair in originalEnvironment) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
    }
    private sealed class DenyExternalHttp(TestStorage storage) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host == "storage.apitests.invalid" && storage.Files.TryGetValue(request.RequestUri.ToString(), out var stored))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stored.Content) };
                response.Content.Headers.ContentType = new(stored.ContentType); return Task.FromResult(response);
            }
            throw new HttpRequestException("API_TEST_OUTBOUND_BLOCKED: " + request.RequestUri?.Host);
        }
    }
}
