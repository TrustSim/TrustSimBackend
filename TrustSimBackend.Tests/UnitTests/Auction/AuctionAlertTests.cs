using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.Alerts;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Migrations;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Services;
using Xunit;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using TrustSimBackend.API.Controllers;
using TrustSimBackend.API.Middlewares;

namespace TrustSimBackend.Tests.UnitTests.AuctionAlerts;

public class AuctionAlertTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper output;
    public AuctionAlertTests(Xunit.Abstractions.ITestOutputHelper output) { this.output = output; }
    private sealed class PostgreSqlFact : FactAttribute
    {
        public PostgreSqlFact() { if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION"))) Skip = "Requires isolated PostgreSQL test database."; }
    }
    private sealed class Schema : IAsyncDisposable
    {
        private readonly string name = "auction_alert_test_" + Guid.NewGuid().ToString("N");
        private readonly string original = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        public DateTime Now = DateTime.UtcNow;
        public readonly Guid Buyer = Guid.NewGuid(), Seller = Guid.NewGuid(), Carrier = Guid.NewGuid(), Category = Guid.NewGuid();
        public readonly Mock<ISystemClock> Clock = new();
        public readonly Mock<IAuctionRealtimeNotifier> Realtime = new();
        public readonly AuctionAlertSettings Settings = new() { Enabled = true, BatchSize = 2 };
        public TrustSimDbContext Context() => new(new DbContextOptionsBuilder<TrustSimDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(original) { SearchPath = name + ",public" }.ConnectionString,
                o => { o.UseVector(); o.ExecutionStrategy(d => new TrustSimExecutionStrategy(d)); }).Options);
        public AuctionAlertService Service(TrustSimDbContext db) => new(db, Clock.Object, Options.Create(Settings));
        public AuctionAlertProcessor Processor(TrustSimDbContext db) => new(db, Clock.Object, Options.Create(Settings), Realtime.Object, NullLogger<AuctionAlertProcessor>.Instance);
        public async Task Init(bool roundtrip = false)
        {
            Clock.SetupGet(x => x.UtcNow).Returns(() => Now);
            await using var c = new NpgsqlConnection(original); await c.OpenAsync();
            await using var q = new NpgsqlCommand($"CREATE SCHEMA \"{name}\"", c); await q.ExecuteNonQueryAsync();
            await using var db = Context(); await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
            if (roundtrip)
            {
                var generator = db.GetService<IMigrationsSqlGenerator>();
                var migration = TrustSimBackend.Tests.Common.MigrationTestGate.RequireInitialCreate();
                foreach (var command in generator.Generate(migration.DownOperations, db.Model)) await db.Database.ExecuteSqlRawAsync(command.CommandText);
                foreach (var command in generator.Generate(migration.UpOperations, db.Model)) await db.Database.ExecuteSqlRawAsync(command.CommandText);
            }
            db.UserAccounts.AddRange(new UserAccount { Id = Buyer, UserName = "buyer", Email = "buyer@test.local" }, new UserAccount { Id = Seller, UserName = "seller", Email = "seller@test.local" });
            db.SimCarriers.Add(new SimCarrier { Id = Carrier, CarrierCode = "VT", CarrierName = "Viettel" });
            db.SimCategories.Add(new SimCategory { Id = Category, CategoryCode = "TEST", CategoryName = "Số đẹp" });
            await db.SaveChangesAsync();
        }
        public async Task<Guid> Auction(AuctionStatus status = AuctionStatus.SCHEDULE, int opensIn = -5, int closesIn = 60, decimal price = 100)
        {
            await using var db = Context();
            var prefix = await db.PhonePrefixes.FirstOrDefaultAsync(x => x.SimCarrierId == Carrier)
                ?? new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "090", SimCarrierId = Carrier };
            var sim = new SimNumber { Id = Guid.NewGuid(), PhoneNumber = "09" + Random.Shared.NextInt64(10000000, 99999999), PhonePrefixId = prefix.Id, PhonePrefix = prefix };
            sim.SimCategoryMappings.Add(new SimCategoryMapping { Id = Guid.NewGuid(), SimNumberId = sim.Id, SimCategoryId = Category });
            var a = new Domain.Entities.Auctions.Auction { Id = Guid.NewGuid(), AuctionCode = Guid.NewGuid().ToString(), AuthorId = Seller,
                SimNumber = sim, SimNumberId = sim.Id, AuctionType = AuctionType.ENGLISH, AuctionStatus = status, StartingPrice = price,
                CurrentPrice = 99999, RegistrationStartAt = Now.AddMinutes(opensIn), RegistrationEndAt = Now.AddMinutes(closesIn),
                StartAt = Now.AddMinutes(closesIn + 5), EndAt = Now.AddMinutes(closesIn + 20) };
            db.Auctions.Add(a); await db.SaveChangesAsync();
            var e = await db.AuctionAlertEvents.SingleAsync(x => x.AuctionId == a.Id); e.CreatedAtUtc = Now;
            await db.SaveChangesAsync(); return a.Id;
        }
        public async Task<AuctionAlertPreference> Preference(Guid? user = null, bool enabled = true, decimal min = 100, decimal max = 100)
        {
            await using var db = Context();
            return await Service(db).SaveAsync(user ?? Buyer, null, new AuctionAlertInput { Name = "SIM đẹp", IsEnabled = enabled,
                AuctionType = AuctionType.ENGLISH, CarrierId = Carrier, CategoryId = Category, MinPrice = min, MaxPrice = max }, default);
        }
        public async Task Drain(int rounds = 6)
        {
            for (var i = 0; i < rounds; i++) { await using var db = Context(); await Processor(db).ProcessAsync(default); Now = Now.AddSeconds(3); }
        }
        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools(); await using var c = new NpgsqlConnection(original); await c.OpenAsync();
            await using var q = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{name}\" CASCADE", c); await q.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(-1, 60, AuctionStatus.SCHEDULE, true)]
    [InlineData(1, 60, AuctionStatus.SCHEDULE, false)]
    [InlineData(-30, 0, AuctionStatus.SCHEDULE, false)]
    [InlineData(-30, 14, AuctionStatus.SCHEDULE, false)]
    [InlineData(-1, 60, AuctionStatus.CANCELLED, false)]
    [InlineData(-1, 60, AuctionStatus.ACTIVE, false)]
    public void RegistrationWindow_ShouldRequireScheduledAndEnoughRemainingTime(int opens, int closes, AuctionStatus status, bool expected)
    {
        var now = DateTime.UtcNow;
        var a = new Domain.Entities.Auctions.Auction { AuctionStatus = status, RegistrationStartAt = now.AddMinutes(opens),
            RegistrationEndAt = now.AddMinutes(closes), StartAt = now.AddMinutes(closes + 5) };
        AuctionAlertProcessor.CanSend(a, new() { CreatedAtUtc = now.AddHours(-1) }, now, new()).Should().Be(expected);
    }
    [Fact]
    public void ShortWindowException_ShouldBeExplicitAndNeverAllowExpiredRegistration()
    {
        var now = DateTime.UtcNow;
        var a = new Domain.Entities.Auctions.Auction { AuctionStatus = AuctionStatus.SCHEDULE, RegistrationStartAt = now,
            RegistrationEndAt = now.AddMinutes(4), StartAt = now.AddMinutes(5) };
        var e = new AuctionAlertEvent { CreatedAtUtc = now };
        AuctionAlertProcessor.CanSend(a, e, now, new()).Should().BeTrue();
        AuctionAlertProcessor.CanSend(a, e, now.AddMinutes(3), new()).Should().BeFalse();
        AuctionAlertProcessor.CanSend(a, e, now, new() { AllowShortRegistrationWindow = false }).Should().BeFalse();
        AuctionAlertProcessor.CanSend(a, e, now.AddMinutes(4), new()).Should().BeFalse();
    }

    [PostgreSqlFact, Trait("Category", "PostgreSqlIntegration")]
    public async Task PreferenceCrud_ShouldEnforceOwnershipValidationVersionAndConcurrentLimit()
    {
        await using var f = new Schema(); await f.Init();
        await using var db = f.Context(); var s = f.Service(db);
        await FluentActions.Invoking(() => s.SaveAsync(f.Buyer, null, new() { Name = "Broad" }, default)).Should().ThrowAsync<BadRequestException>();
        await FluentActions.Invoking(() => s.SaveAsync(f.Buyer, null, new() { Name = "Broad", MinPrice = 0 }, default)).Should().ThrowAsync<BadRequestException>();
        await FluentActions.Invoking(() => s.SaveAsync(f.Buyer, null, new() { Name = "Bad", MinPrice = 20, MaxPrice = 10 }, default)).Should().ThrowAsync<BadRequestException>();
        var p = await f.Preference();
        await FluentActions.Invoking(() => s.SaveAsync(f.Seller, p.Id, new() { Name = "Other", MinPrice = 10, ExpectedVersion = 1 }, default)).Should().ThrowAsync<NotFoundException>();
        await FluentActions.Invoking(() => s.DeleteAsync(f.Seller, p.Id, 1, default)).Should().ThrowAsync<NotFoundException>();
        await s.SaveAsync(f.Buyer, p.Id, new() { Name = "Changed", MinPrice = 10, ExpectedVersion = p.Version, IsEnabled = false }, default);
        await FluentActions.Invoking(() => s.DeleteAsync(f.Buyer, p.Id, p.Version, default)).Should().ThrowAsync<AuctionAlertConflictException>();
        f.Settings.MaxPreferences = 2;
        async Task<bool> Add() { await using var c = f.Context(); try { await f.Service(c).SaveAsync(f.Buyer, null, new() { Name = "Concurrent", MinPrice = 1 }, default); return true; } catch (BadRequestException) { return false; } }
        (await Task.WhenAll(Task.Run(Add), Task.Run(Add))).Count(x => x).Should().Be(1);
        (await s.ListAsync(f.Buyer, default)).Should().HaveCount(2);
    }

    [PostgreSqlFact, Trait("Category", "PostgreSqlIntegration")]
    public async Task Matching_TwoWorkersMultiplePreferencesAndRealtimeFailure_ShouldPersistOneInboxAndRetryOnlyRealtime()
    {
        await using var f = new Schema(); await f.Init();
        await f.Preference(); await f.Preference(); await f.Preference(f.Seller);
        var auction = await f.Auction();
        f.Realtime.Setup(x => x.NotifyPersonalNotificationAsync(It.IsAny<Guid>(), It.IsAny<Application.Features.System.DTOs.Responses.NotificationDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Temporary realtime outage"));
        async Task Run() { await using var db = f.Context(); await f.Processor(db).ProcessAsync(default); }
        await Task.WhenAll(Task.Run(Run), Task.Run(Run));
        await f.Drain();
        await using var check = f.Context();
        (await check.Notifications.CountAsync(x => x.NotificationType == NotificationType.AUCTION_MATCHED)).Should().Be(1);
        var delivery = await check.AuctionAlertDeliveries.SingleAsync(); delivery.UserId.Should().Be(f.Buyer); delivery.Attempts.Should().BeGreaterThan(0);
        delivery.Status.Should().Be("PENDING");
        f.Realtime.Reset(); f.Now = f.Now.AddMinutes(10); await f.Drain();
        check.ChangeTracker.Clear(); (await check.AuctionAlertDeliveries.SingleAsync()).Status.Should().Be("DELIVERED");
        (await check.Notifications.CountAsync()).Should().Be(1);
        (await check.AuctionAlertEvents.SingleAsync(x => x.AuctionId == auction)).Status.Should().Be("COMPLETED");
    }

    [PostgreSqlFact, Trait("Category", "PostgreSqlIntegration")]
    public async Task FiltersAndEligibility_ShouldExcludeDisabledInactiveSellerRegisteredOverlapAndOutsidePrice()
    {
        await using var f = new Schema(); await f.Init();
        await f.Preference(enabled: false); await f.Preference(min: 101, max: 110); await f.Preference(f.Seller);
        await f.Auction(); await f.Drain();
        await using var db = f.Context(); (await db.Notifications.CountAsync()).Should().Be(0);
        var p = await f.Preference();
        var a = await f.Auction();
        db.AuctionParticipants.Add(new() { Id = Guid.NewGuid(), AuctionId = a, UserAccountId = f.Buyer, Status = ParticipantStatus.REGISTERED, JoinedAt = f.Now });
        await db.SaveChangesAsync(); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(0);
        await f.Auction(); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(0); // overlapping registered auction
        await db.AuctionParticipants.ExecuteDeleteAsync();
        await db.UserAccounts.Where(x => x.Id == f.Buyer).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false));
        await f.Auction(); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(0);
    }

    [PostgreSqlFact, Trait("Category", "PostgreSqlIntegration")]
    public async Task FutureCancelledAndQuota_ShouldRespectWindowAndRollingDailyLimit()
    {
        await using var f = new Schema(); await f.Init(); await f.Preference();
        await f.Auction(opensIn: 30, closesIn: 120); await f.Drain();
        await using var db = f.Context(); (await db.Notifications.CountAsync()).Should().Be(0);
        await f.Auction(AuctionStatus.CANCELLED); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(0);
        await f.Auction(); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(1);
        await f.Auction(); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(1);
        f.Now = f.Now.AddHours(7); await f.Auction(); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(2);
        f.Now = f.Now.AddHours(7); await f.Auction(); await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(2);
        (await db.AuctionAlertDeliveries.CountAsync(x => x.Status == "QUOTA_SKIPPED")).Should().Be(2);
    }

    [PostgreSqlFact, Trait("Category", "PostgreSqlIntegration")]
    public async Task MigrationDownUpAndAuctionTransactionRollback_ShouldLeaveNoOrphanEvent()
    {
        await using var f = new Schema(); await f.Init(roundtrip: true); await using var db = f.Context();
        await f.Preference(); var id = await f.Auction();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var a = await db.Auctions.AsNoTracking().SingleAsync(x => x.Id == id); a.Id = Guid.NewGuid(); a.AuctionCode = "ROLLBACK";
            db.Auctions.Add(a); await db.SaveChangesAsync(); await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear(); (await db.Auctions.CountAsync()).Should().Be(1); (await db.AuctionAlertEvents.CountAsync()).Should().Be(1);
    }

    [PostgreSqlFact, Trait("Category", "PostgreSqlIntegration")]
    public async Task FeatureFlagAndManualRecovery_ShouldPauseAndRecoverWithoutDuplicatingInbox()
    {
        await using var f = new Schema(); await f.Init(); await f.Preference(); await f.Auction();
        f.Settings.Enabled = false; await f.Drain(); await using var db = f.Context();
        (await db.Notifications.CountAsync()).Should().Be(0);
        f.Settings.Enabled = true;
        f.Realtime.Setup(x => x.NotifyPersonalNotificationAsync(It.IsAny<Guid>(), It.IsAny<Application.Features.System.DTOs.Responses.NotificationDto>(), It.IsAny<CancellationToken>())).ThrowsAsync(new Exception("offline"));
        for (var i = 0; i < 9; i++) { await f.Drain(1); f.Now = f.Now.AddMinutes(6); }
        var ops = await f.Service(db).OperationsAsync(default);
        ops.FailedDeliveries.Should().ContainSingle(x => x.Status == "MANUAL_RECOVERY");
        f.Realtime.Reset(); await f.Service(db).RetryAsync(ops.FailedDeliveries[0].Id, true, default);
        await f.Drain(); (await db.Notifications.CountAsync()).Should().Be(1);
        (await db.AuctionAlertDeliveries.AsNoTracking().SingleAsync()).Status.Should().Be("DELIVERED");
    }

    [PostgreSqlFact, Trait("Category", "PostgreSqlIntegration")]
    public async Task HttpApi_RealJwtAndMiddleware_ShouldEnforceAuthenticationOwnershipAdminRoleAndConflictContract()
    {
        await using var f = new Schema(); await f.Init();
        var secret = "auction-alert-http-test-only-" + Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["JwtSettings:SecretKey"] = secret, ["JwtSettings:Issuer"] = "AuctionTest", ["JwtSettings:Audience"] = "AuctionTest" });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped(_ => f.Context());
        builder.Services.AddSingleton<ISystemClock>(f.Clock.Object);
        builder.Services.AddSingleton<IOptions<AuctionAlertSettings>>(Options.Create(f.Settings));
        builder.Services.AddScoped<IAuctionAlertService, AuctionAlertService>();
        builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
        builder.Services.AddSingleton(Mock.Of<ITokenBlacklistService>());
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o => o.TokenValidationParameters = new() {
            ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
            ValidateIssuer = true, ValidIssuer = "AuctionTest", ValidateAudience = true, ValidAudience = "AuctionTest", ValidateLifetime = true });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(AuctionAlertsController).Assembly)
            .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        await using var app = builder.Build();
        app.UseMiddleware<GlobalExceptionMiddleware>(); app.UseRouting(); app.UseAuthentication();
        app.UseMiddleware<UserContextMiddleware>(); app.UseAuthorization(); app.MapControllers();
        await app.StartAsync();
        try
        {
            HttpClient Client(Guid? user = null, string role = "USER")
            {
                var c = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
                if (user.HasValue)
                {
                    var jwt = new JwtSecurityToken("AuctionTest", "AuctionTest", [new(ClaimTypes.NameIdentifier, user.Value.ToString()), new(ClaimTypes.Role, role)],
                        DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(10), new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256));
                    c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
                }
                return c;
            }
            using var anonymous = Client(); using var buyer = Client(f.Buyer); using var seller = Client(f.Seller);
            using var consultant = Client(f.Seller, "CONSULTANT"); using var admin = Client(f.Seller, "ADMIN");
            (await anonymous.GetAsync("/api/AuctionAlerts")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await buyer.PostAsJsonAsync("/api/AuctionAlerts", new { name = "Too broad" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var created = await buyer.PostAsJsonAsync("/api/AuctionAlerts", new { name = "My SIM", auctionType = 0, userId = f.Seller, minPrice = 100, maxPrice = 200 });
            created.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await created.Content.ReadFromJsonAsync<JsonElement>(); var data = body.GetProperty("data");
            data.GetProperty("userId").GetGuid().Should().Be(f.Buyer);
            data.GetProperty("auctionType").GetString().Should().Be("ENGLISH");
            var id = data.GetProperty("id").GetGuid();
            (await seller.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var updated = await buyer.PutAsJsonAsync($"/api/AuctionAlerts/{id}", new { name = "Updated", auctionType = "ENGLISH", minPrice = 100, expectedVersion = 1, isEnabled = false });
            updated.StatusCode.Should().Be(HttpStatusCode.OK);
            var conflict = await buyer.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=1"); conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await conflict.Content.ReadAsStringAsync()).Should().Contain("Nhu");
            (await buyer.GetAsync("/api/AuctionAlerts/maintenance")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await consultant.GetAsync("/api/AuctionAlerts/maintenance")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await admin.GetAsync("/api/AuctionAlerts/maintenance")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await buyer.DeleteAsync($"/api/AuctionAlerts/{id}?expectedVersion=2")).StatusCode.Should().Be(HttpStatusCode.OK);
            var list = await buyer.GetFromJsonAsync<JsonElement>("/api/AuctionAlerts"); list.GetProperty("data").GetArrayLength().Should().Be(0);
        }
        finally { await app.StopAsync(); }
    }

    [PostgreSqlFact, Trait("Category", "AuctionAlertLoad")]
    public async Task HundredSimultaneousAuctions_ThousandRecipients_ShouldCommitAllInboxesWithinFiveMinutes()
    {
        await using var f = new Schema(); await f.Init();
        f.Settings.BatchSize = 500; f.Settings.DailyLimit = 1000; f.Settings.MinGapHours = 0;
        await using (var seed = f.Context())
        {
            for (var i = 0; i < 1000; i++)
            {
                var user = Guid.NewGuid();
                seed.UserAccounts.Add(new() { Id = user, UserName = "load_" + user.ToString("N"), Email = user.ToString("N") + "@load.test" });
                seed.AuctionAlertPreferences.Add(new() { UserId = user, Name = "Load", MinPrice = 100, MaxPrice = 100,
                    CreatedAt = f.Now, UpdatedAt = f.Now });
            }
            await seed.SaveChangesAsync();
        }
        for (var i = 0; i < 100; i++) await f.Auction();
        f.Clock.SetupGet(x => x.UtcNow).Returns(() => DateTime.UtcNow);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 400 && watch.Elapsed < TimeSpan.FromMinutes(5); i++)
        {
            await using var db = f.Context(); await f.Processor(db).ProcessAsync(default, dispatchRealtime: false);
            if (!await db.AuctionAlertEvents.AnyAsync(x => x.Status == "PENDING")) break;
        }
        await using var check = f.Context();
        var count = await check.Notifications.CountAsync(x => x.NotificationType == NotificationType.AUCTION_MATCHED);
        output.WriteLine($"100 auctions x 1,000 recipients: {count} inbox rows in {watch.Elapsed.TotalSeconds:F2}s (local PostgreSQL, mocked realtime; quota relaxed for throughput test). Pending realtime: {await check.AuctionAlertDeliveries.CountAsync(x => x.Status == "PENDING")}");
        count.Should().Be(100_000); watch.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(5));
        var plan = await check.Database.SqlQueryRaw<string>("EXPLAIN ANALYZE SELECT id FROM auction_alert_preferences WHERE is_enabled AND min_price <= 100 AND max_price >= 100 ORDER BY id LIMIT 500").ToListAsync();
        foreach (var line in plan) output.WriteLine(line);
    }
}
