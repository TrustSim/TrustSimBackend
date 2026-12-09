using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Persistence;

public sealed partial class DemoDbSeeder(TrustSimDbContext db, IServiceProvider services)
{
    private const string Dataset = "trustsim-demo-v1";
    private const string Password = "Password123@";
    private const string Pin = "123456";
    public const string SignatureSample = """[[{"x":0,"y":0.9},{"x":0.25,"y":0.3},{"x":0.5,"y":0.1},{"x":0.75,"y":0.4},{"x":1,"y":0.8}]]""";

    private readonly DateTime now = DateTime.UtcNow;
    private readonly ILedgerService ledger = services.GetRequiredService<ILedgerService>();
    private readonly Dictionary<string, Wallet> wallets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UserSecurityProfile> signatures = new(StringComparer.Ordinal);

    public async Task SeedAsync()
    {
        // The final account is also the completion marker, committed with the whole dataset.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1917140241)");
        if (!await db.UserAccounts.AnyAsync(account => account.Id == Id("user:demo_staff")))
        {
            await DbSeeder.SeedDemoCatalogAsync(db);
            await SeedUsersAsync();
            await SeedMarketplaceAsync();
            await SeedScenariosAsync();
            await db.SaveChangesAsync();
        }
        else
        {
            await DbSeeder.SeedCarrierCatalogAsync(db);
        }

        await SeedDefaultAccountsAsync();
        await EnsureLiveAccountsCanSignAsync();

        await transaction.CommitAsync();
        await ScheduleAsync();
    }

    private static Guid Id(string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{Dataset}:{key}")).AsSpan(0, 16));

    private static string MarketName(int index)
    {
        string[] surnames = ["Nguyễn", "Trần", "Lê", "Phạm", "Võ", "Đặng", "Hoàng", "Vũ", "Đỗ", "Bùi"];
        string[] names = ["Minh An", "Thảo Vy", "Gia Hưng", "Tuấn Kiệt", "Ngọc Mai", "Bảo Long", "Thanh Trúc", "Hải Nam", "Hoài Linh", "Khánh Duy"];
        return $"{surnames[index % surnames.Length]} {names[(index / 10 + index) % names.Length]}";
    }

    private async Task SeedUsersAsync()
    {
        for (var i = 0; i < 50; i++)
        {
            var verification = i is 46 or 47 ? VerificationStatus.PENDING_VERIFICATION
                : i == 48 ? VerificationStatus.REJECTED : VerificationStatus.VERIFIED;
            await AddUserAsync(MarketUser(i), MarketName(i), 45_000_000, verification);
        }

        await AddUserAsync("demo_seller", "Trần Minh Phát", 10_000_000, signing: true);
        await AddUserAsync("demo_buyer", "Lê Gia Bảo", 700_000, signing: true);
        await AddUserAsync("demo_bidder", "Nguyễn Hoàng Nam", 5_400_000);
        await AddUserAsync("demo_bid_limit", "Phạm Minh Anh", 300_000);
        await AddUserAsync("demo_winner", "Đặng Quốc Huy", 500_000);
        await AddUserAsync("demo_runnerup", "Võ Khánh Linh", 3_200_000);
        await AddUserAsync("demo_expiry", "Bùi Hải Đăng", 500_000);
        await AddUserAsync("demo_dutch", "Đỗ Thanh Vy", 1_500_000);
        await AddUserAsync("demo_staff", "Hoàng Thu Hà", 0, role: UserRole.CONSULTANT);
        await AddUserAsync("demo_admin", "Vũ Anh Tuấn", 0, role: UserRole.ADMIN);
    }

    private static string MarketUser(int index) => $"market_demo_{index + 1:D2}";

    private async Task AddUserAsync(string username, string name, decimal funding,
        VerificationStatus verification = VerificationStatus.VERIFIED, bool signing = false, UserRole role = UserRole.USER)
    {
        var account = new UserAccount
        {
            Id = Id($"user:{username}"),
            UserName = username,
            NormalizedUserName = username.ToUpperInvariant(),
            Email = $"{username}@trustsim.demo",
            NormalizedEmail = $"{username}@trustsim.demo".ToUpperInvariant(),
            EmailConfirmed = true,
            SecurityStamp = Id($"stamp:{username}").ToString(),
            Role = role
        };
        account.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(account, Password);
        var profile = new UserProfile
        {
            Id = Id($"profile:{username}"), UserAccountId = account.Id,
            FullName = name, VerificationStatus = verification
        };
        var wallet = new Wallet
        {
            Id = Id($"wallet:{username}"), UserAccountId = account.Id, WalletStatus = WalletStatus.ACTIVE
        };

        db.UserAccounts.Add(account);
        db.UserProfiles.Add(profile);
        if (verification != VerificationStatus.VERIFIED)
        {
            db.IdentityVerifications.Add(new IdentityVerification
            {
                Id = Id($"identity-review:{username}"), UserProfileId = profile.Id,
                VerificationStatus = verification, VerificationMethod = "DEMO",
                SubmittedAt = now.AddHours(-3), UserConfirmedAt = now.AddHours(-3),
                VerifiedAt = verification == VerificationStatus.REJECTED ? now.AddHours(-1) : null,
                RejectionReason = verification == VerificationStatus.REJECTED ? "Ảnh giấy tờ mẫu bị mờ." : null
            });
        }
        db.Wallets.Add(wallet);
        var roleId = await db.Roles.Where(entry => entry.NormalizedName == role.ToString())
            .Select(entry => entry.Id).SingleAsync();
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = account.Id, RoleId = roleId });

        if (signing)
        {
            account.TransactionPinHash = DbSeeder.HashSeedPin(Pin);
            account.PinUpdatedAt = now;
            var profileId = Id($"signature:{username}");
            var (label, publicKey) = await EnsureSigningKeyAsync(account.Id, profileId);
            var signature = new UserSecurityProfile
            {
                Id = profileId, UserAccountId = account.Id, SignatureName = "Chữ ký demo",
                IsActive = true, HsmKeyLabel = label, PublicKey = publicKey, RequireHandwrittenMatch = true,
                BaselineSignatureStrokesJson = SignatureSample
            };
            db.UserSecurityProfiles.Add(signature);
            signatures.Add(username, signature);
        }

        wallets.Add(username, wallet);
        await db.SaveChangesAsync();
        if (funding > 0)
            await RecordAsync(wallet, funding, AuctionTransactionType.TOP_UP_CREDIT,
                () => ledger.PostDepositAsync(wallet.Id, funding, $"DEMO-FUND-{username}", null));
    }

    private async Task EnsureLiveAccountsCanSignAsync()
    {
        string[] users = ["demo_bidder", "demo_bidder_retry", "demo_bid_limit", "demo_bid_limit_retry",
            "demo_winner", "demo_runnerup", "demo_expiry", "demo_dutch", "demo_dutch_ready"];
        foreach (var name in users)
        {
            var id = Id($"user:{name}");
            var account = await db.UserAccounts.SingleAsync(user => user.Id == id);
            if (await db.UserSecurityProfiles.AnyAsync(profile => profile.UserAccountId == id))
                continue;

            account.TransactionPinHash ??= DbSeeder.HashSeedPin(Pin);
            account.PinUpdatedAt ??= now;
            await GetSignatureAsync(name);
        }
    }

    private async Task<(string Label, string PublicKey)> EnsureSigningKeyAsync(Guid userId, Guid profileId)
    {
        var signing = services.GetRequiredService<IUserMobileSigningService>();
        try
        {
            return await signing.CreateKeyPairAsync(userId, profileId);
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            var label = signing.BuildKeyLabel(userId, profileId);
            return (label, await services.GetRequiredService<ISoftHsmClient>().GetPublicKeyPemAsync(label));
        }
    }

    private async Task RecordAsync(Wallet wallet, decimal amount, AuctionTransactionType type,
        Func<Task<LedgerJournal>> post, Guid? auctionId = null, Guid? escrowId = null, Guid? transactionId = null)
    {
        var before = wallet.AvailableBalance;
        var journal = await post();
        db.AuctionTransactions.Add(new AuctionTransaction
        {
            Id = transactionId ?? Guid.NewGuid(), WalletId = wallet.Id, AuctionId = auctionId, EscrowId = escrowId,
            LedgerJournalId = journal.Id, JournalCode = journal.JournalCode, Amount = amount,
            AuctionTransactionType = type, TransactionStatus = TransactionStatus.COMPLETED,
            CompletedAt = now, BalanceBefore = before, BalanceAfter = wallet.AvailableBalance
        });
        await db.SaveChangesAsync();
    }
}
