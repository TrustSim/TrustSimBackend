using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Persistence;

public sealed partial class DemoDbSeeder
{
    private async Task SeedDefaultAccountsAsync()
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var databaseName = configuration["Demo:LegacyAccountsDatabase"];
        TrustSimDbContext? source = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(databaseName))
            {
                var connection = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
                {
                    Database = databaseName
                };
                if (connection.Database == db.Database.GetDbConnection().Database)
                    throw new InvalidOperationException("The legacy account source must differ from the demo database.");

                var options = new DbContextOptionsBuilder<TrustSimDbContext>()
                    .UseNpgsql(connection.ConnectionString, postgres => postgres.UseVector())
                    .UseSnakeCaseNamingConvention().Options;
                source = new TrustSimDbContext(options);
                // An absent source means a fresh installation. Other connection errors must surface.
                try
                {
                    await source.Database.OpenConnectionAsync();
                }
                catch (PostgresException error) when (error.SqlState == "3D000")
                {
                    await source.DisposeAsync();
                    source = null;
                }
            }

            foreach (var seed in DbSeeder.GetDefaultAccounts())
                await AddDefaultAccountAsync(seed, source);

            // Run even for accounts imported by an earlier version of the seeder.
            if (source != null)
                await SeedLegacyVerificationAndSimsAsync(source);

            await DbSeeder.SeedDefaultIdentityVerificationsAsync(db, onlyMissing: true);
            await DbSeeder.SeedSimsAndOwnershipsAsync(db, onlyMissing: true);
        }
        finally
        {
            if (source != null)
                await source.DisposeAsync();
        }
    }

    private async Task AddDefaultAccountAsync(DefaultAccountSeed seed, TrustSimDbContext? source)
    {
        var original = source == null ? null : await source.UserAccounts.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(account => account.Id == seed.Id);
        var account = original ?? new UserAccount
        {
            Id = seed.Id, UserName = seed.UserName, NormalizedUserName = seed.UserName.ToUpperInvariant(),
            Email = seed.Email, NormalizedEmail = seed.Email.ToUpperInvariant(),
            EmailConfirmed = true, PhoneNumber = seed.Phone, PhoneNumberConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(), Role = seed.Role
        };
        if (original == null)
            account.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(account, Password);

        var existing = await db.UserAccounts.IgnoreQueryFilters().SingleOrDefaultAsync(user => user.Id == account.Id);
        if (existing != null)
        {
            if (seed.UserName == "user_suspicious_bot")
            {
                var botWallet = await db.Wallets.FirstOrDefaultAsync(w => w.UserAccountId == existing.Id);
                if (botWallet != null && botWallet.WalletStatus == WalletStatus.FROZEN)
                {
                    botWallet.WalletStatus = WalletStatus.LOCKED;
                    botWallet.FrozenAt ??= DateTime.UtcNow;
                    botWallet.FrozenReason ??= "[SEED_FRAUD_BOT] Tài khoản nghi vấn hành vi tự động / spam đấu giá.";
                }
            }
            return;
        }
        if (await db.UserAccounts.IgnoreQueryFilters().AnyAsync(user =>
            user.NormalizedUserName == account.NormalizedUserName || user.NormalizedEmail == account.NormalizedEmail))
            throw new InvalidOperationException($"Default account {seed.UserName} conflicts with an existing demo login.");

        var profile = source == null ? null : await source.UserProfiles.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(value => value.UserAccountId == account.Id);
        profile ??= new UserProfile
        {
            Id = seed.ProfileId, UserAccountId = account.Id, FullName = seed.FullName,
            Email = seed.Email, PhoneNumber = seed.Phone, IdentityNumber = seed.Identity,
            DateOfBirth = seed.Dob, VerificationStatus = seed.Status
        };
        db.UserAccounts.Add(account);
        db.UserProfiles.Add(profile);
        var isFraudBot = seed.UserName == "user_suspicious_bot";
        var wallet = new Wallet
        {
            Id = seed.WalletId, UserAccountId = account.Id,
            WalletStatus = isFraudBot ? WalletStatus.LOCKED : WalletStatus.ACTIVE,
            FrozenAt = isFraudBot ? DateTime.UtcNow : null,
            FrozenReason = isFraudBot ? "[SEED_FRAUD_BOT] Tài khoản nghi vấn hành vi tự động / spam đấu giá." : null
        };
        db.Wallets.Add(wallet);

        var roleNames = original == null ? new List<string>() : await (
            from membership in source!.UserRoles
            join role in source.Roles on membership.RoleId equals role.Id
            where membership.UserId == account.Id
            select role.NormalizedName!).ToListAsync();
        if (roleNames.Count == 0)
            roleNames.Add(account.Role.ToString().ToUpperInvariant());
        foreach (var name in roleNames)
        {
            var roleId = await db.Roles.Where(role => role.NormalizedName == name).Select(role => role.Id).SingleAsync();
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = account.Id, RoleId = roleId });
        }
        if (original != null)
        {
            var claims = await source!.UserClaims.AsNoTracking().Where(claim => claim.UserId == account.Id).ToArrayAsync();
            foreach (var claim in claims)
                db.UserClaims.Add(new IdentityUserClaim<Guid>
                {
                    UserId = account.Id, ClaimType = claim.ClaimType, ClaimValue = claim.ClaimValue
                });
        }
        await db.SaveChangesAsync();
        // Initial funding is posted to the demo ledger; legacy locked deposits belong to the old auctions.
        var initialFunding = seed.UserName == "nguyenquan" ? 4_000m : seed.Available;
        if (initialFunding > 0)
            await RecordAsync(wallet, initialFunding, AuctionTransactionType.TOP_UP_CREDIT,
                () => ledger.PostDepositAsync(wallet.Id, initialFunding, $"DEMO-DEFAULT-{seed.UserName}", null));
    }
}
