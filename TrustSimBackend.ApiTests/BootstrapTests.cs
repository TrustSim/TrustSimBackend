using Microsoft.EntityFrameworkCore;
using Npgsql;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.ApiTests;

public class BootstrapTests
{
    [Fact]
    public async Task Bootstrap_ExplicitIsolatedDatabaseForExistingPostgresSuites()
    {
        var source = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION") ?? throw new InvalidOperationException("Test connection missing");
        var config = new NpgsqlConnectionStringBuilder(source);
        Assert.True(config.Host is "127.0.0.1" or "localhost" && config.Database!.StartsWith("trustsim_apitests_"));
        await using var db = new TrustSimDbContext(new DbContextOptionsBuilder<TrustSimDbContext>().UseNpgsql(source, o => o.UseVector()).Options);
        // The extension belongs to public, not to the first short-lived schema of a parallel test.
        await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public");
        await db.Database.EnsureCreatedAsync();
        Assert.True(await db.Database.CanConnectAsync());
    }
}
