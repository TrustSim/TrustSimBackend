using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Infrastructure.Services.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Sim;
using TrustSimBackend.Domain.Entities.Ai;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Services.Financial;

namespace TrustSimBackend.Infrastructure.Persistence;

/// <summary>
/// Nạp dữ liệu ban đầu (Master Data, AI SIM Valuation RAG Knowledge & Test Scenarios) vào Database khi ứng dụng khởi động.
/// Tuân thủ quy chuẩn cây phụ thuộc (Level 0 -> Level 6) và đảm bảo Idempotent (chạy lại không lỗi).
/// Tất cả GUID sử dụng chuỗi Hexadecimal chuẩn [0-9a-f].
/// </summary>
public static class DbSeeder
{
    // Hash mật khẩu "Password123@" theo chuẩn ASP.NET Core Identity PBKDF2
    private static readonly string DefaultPasswordHash = new PasswordHasher<UserAccount>().HashPassword(null!, "Password123@");
    // Hash mã PIN mặc định "123456" cho các tài khoản email giả (khớp định dạng UserPinService)
    private static readonly string DefaultSeedPinHash = HashSeedPin("123456");

    // Các email thật: KHÔNG seed sẵn Mã PIN và Chữ ký số để tự thao tác thật trên app
    private static readonly HashSet<string> RealEmails = new(StringComparer.OrdinalIgnoreCase)
    {
        "nguyenquan06022004@gmail.com",
        "supperidol6224@gmail.com",
        "quanidol6224@gmail.com"
    };

    internal static string HashSeedPin(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"100000.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    internal static async Task SeedDemoCatalogAsync(TrustSimDbContext context)
    {
        await SeedRolesAsync(context);
        await SeedMasterCatalogAsync(context);
        await SeedCarrierCatalogAsync(context);
    }

    public static async Task SeedAsync(TrustSimDbContext context, IServiceProvider? serviceProvider = null)
    {
        // 0. Seed ASP.NET Identity Roles
        await SeedRolesAsync(context);

        // 1. Level 0: Bảng danh mục cơ bản & Documents
        await SeedMasterCatalogAsync(context);

        // 2. Level 1: Đầu số (PhonePrefixes)
        await SeedCarrierCatalogAsync(context);

        // 3. Level 0 & 1: Danh sách 10 Tài khoản, Hồ sơ, Cặp khóa PKI & Ví điện tử
        await SeedAccountsProfilesAndWalletsAsync(context, serviceProvider);

        // 4. Level 2 & 3: Kho SIM số đẹp, Phân loại danh mục & Quyền sở hữu ban đầu
        await SeedSimsAndOwnershipsAsync(context);

        // 5. Level 3 & 4: Tri thức RAG nghiên cứu thị trường & Lịch sử Định giá AI
        await SeedAiValuationAndRagDocumentsAsync(context, serviceProvider);

        // 6. Level 4 & 5: Các phiên đấu giá (English, Dutch, End), Quy tắc, Người tham gia, Bids & Gian lận
        await SeedAuctionsAndBidsAsync(context);

        // 6.1 Khóa cọc cam kết bán cho các phiên đấu giá mẫu có SellerDepositAmount > 0 vào Sổ cái Kép
        await SeedSellerListingDepositLocksAsync(context, serviceProvider);

        // 7. Level 4 -> 6: Giao dịch chuyển nhượng, Hợp đồng số, Ký quỹ Escrow, Chữ ký số & Bằng chứng
        await SeedTradeAndContractsAsync(context);

        // 8. Level 6: Thông báo người dùng & Nhật ký kiểm toán hệ thống
        await SeedNotificationsAndAuditLogsAsync(context);

        Console.WriteLine("[DbSeeder] ✅ Toàn bộ Seed Data đa kịch bản và AI SIM Valuation đã được nạp thành công.");
    }

    // ─────────────────────────────────────────────────────────────
    //  1. Level 0: Master Catalog (Nhà mạng, Nhịp số, Danh mục, Docs)
    // ─────────────────────────────────────────────────────────────
    private static async Task SeedMasterCatalogAsync(TrustSimDbContext context)
    {
        // 1. FormatRhythms (f1000000-...) - Danh mục các mẫu ngắt nhịp số (Cadence Partition Templates)
        var rhythms = SimCatalogDefaults.BuildDefaultFormatRhythms();

        foreach (var r in rhythms)
        {
            var existing = await context.FormatRhythms.FirstOrDefaultAsync(x => x.Id == r.Id || x.Value == r.Value);
            if (existing == null)
            {
                await context.FormatRhythms.AddAsync(r);
            }
            else
            {
                existing.FormatRhythmName = r.FormatRhythmName;
                existing.BasePriceFactor = r.BasePriceFactor;
                existing.Description = r.Description;
            }
        }
        await context.SaveChangesAsync();

        // 2. SimCategories (ca000000-...) - Danh mục tổ hợp số kèm PatternRegex & MatchScope
        var categories = SimCatalogDefaults.BuildDefaultSimCategories();

        foreach (var c in categories)
        {
            var existing = await context.SimCategories.FirstOrDefaultAsync(x => x.Id == c.Id || x.CategoryCode == c.CategoryCode);
            if (existing == null)
            {
                await context.SimCategories.AddAsync(c);
            }
            else
            {
                existing.CategoryName = c.CategoryName;
                existing.ValuationMultiplier = c.ValuationMultiplier;
                existing.Description = c.Description;
                existing.PatternRegex = c.PatternRegex;
                existing.MatchScope = c.MatchScope;
            }
        }
        await context.SaveChangesAsync();

    }

    internal static async Task SeedCarrierCatalogAsync(TrustSimDbContext context)
    {
        var existingCarriers = await context.SimCarriers.ToListAsync();
        var reservedIds = (await context.SimCarriers.IgnoreQueryFilters()
            .Select(carrier => carrier.Id).ToListAsync()).ToHashSet();
        var persistedIds = new Dictionary<Guid, Guid>();

        foreach (var carrier in SimCarrierSeedCatalog.CreateCarriers())
        {
            var seedId = carrier.Id;
            // Older master-data seeds used different codes and reused the Wintel/iTel IDs.
            var legacyCode = carrier.CarrierCode switch
            {
                "MBF" => "VMS",
                "RDD" => "WNT",
                "GMB" => "GML",
                _ => carrier.CarrierCode,
            };
            var existing = existingCarriers.FirstOrDefault(item => item.CarrierCode == carrier.CarrierCode)
                ?? existingCarriers.FirstOrDefault(item => item.CarrierCode == legacyCode);
            if (existing is null)
            {
                if (reservedIds.Contains(carrier.Id))
                    carrier.Id = Guid.NewGuid();

                reservedIds.Add(carrier.Id);
                await context.SimCarriers.AddAsync(carrier);
                existing = carrier;
            }
            else
            {
                existing.CarrierName = carrier.CarrierName;
                existing.LogoImg = carrier.LogoImg;
            }

            persistedIds.Add(seedId, existing.Id);
        }

        foreach (var prefix in SimCarrierSeedCatalog.CreatePrefixes())
        {
            var existing = await context.PhonePrefixes.IgnoreQueryFilters()
                .FirstOrDefaultAsync(item => item.PrefixValue == prefix.PrefixValue);
            prefix.SimCarrierId = persistedIds[prefix.SimCarrierId];
            if (existing is null)
            {
                await context.PhonePrefixes.AddAsync(prefix);
            }
            else if (!existing.IsDeleted)
            {
                existing.PrefixReputationScore = prefix.PrefixReputationScore;
                existing.SimCarrierId = prefix.SimCarrierId;
            }
        }

        // Clean up the old seeded prefix only when no SIM, including soft-deleted SIMs, references it.
        var unsupportedPrefixId = Guid.Parse("cb000000-0000-0000-0000-000000000031");
        var unsupportedPrefix = await context.PhonePrefixes.FirstOrDefaultAsync(
            item => item.Id == unsupportedPrefixId && item.PrefixValue == "054");
        if (unsupportedPrefix is not null && !await context.SimNumbers.IgnoreQueryFilters()
            .AnyAsync(sim => sim.PhonePrefixId == unsupportedPrefixId))
        {
            context.PhonePrefixes.Remove(unsupportedPrefix);
        }

        await context.SaveChangesAsync();
    }

    // ─────────────────────────────────────────────────────────────
    //  0. ASP.NET Core Identity Roles (ADMIN, USER, CONSULTANT)
    // ─────────────────────────────────────────────────────────────
    private static async Task SeedRolesAsync(TrustSimDbContext context)
    {
        var roles = new[] { "ADMIN", "USER", "CONSULTANT" };
        foreach (var roleName in roles)
        {
            if (!await context.Roles.AnyAsync(r => r.NormalizedName == roleName))
            {
                await context.Roles.AddAsync(new IdentityRole<Guid>
                {
                    Id = Guid.NewGuid(),
                    Name = roleName,
                    NormalizedName = roleName,
                    ConcurrencyStamp = Guid.NewGuid().ToString()
                });
            }
        }
        await context.SaveChangesAsync();
    }

    // ─────────────────────────────────────────────────────────────
    //  3. Level 0 & 1: 10 Tài khoản, Hồ sơ, Cặp khóa PKI & Ví tiền
    // ─────────────────────────────────────────────────────────────
    internal static DefaultAccountSeed[] GetDefaultAccounts()
    {
        return new DefaultAccountSeed[]
        {
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000001"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000001"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000001"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000001"), UserName = "admin",               Email = "admin@trustsim.vn",          Role = UserRole.ADMIN,      FullName = "Tổng Quản Trị Hệ Thống",          Phone = "0900000001", Identity = "001088000001", Dob = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 1000000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000002"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000002"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000002"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000002"), UserName = "consultant_01",       Email = "consultant01@trustsim.vn",  Role = UserRole.CONSULTANT, FullName = "Lê Hoàng Chuyên Viên",              Phone = "0900000002", Identity = "079092000002", Dob = new DateTime(1992, 5, 15, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 0m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000003"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000003"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000003"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000003"), UserName = "seller_vip_phuquy",   Email = "supperidol6224@gmail.com",   Role = UserRole.USER,       FullName = "Trần Phú Quý (SIM Phú Quý)",       Phone = "0909999001", Identity = "001085009999", Dob = new DateTime(1985, 10, 20, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 1000000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000004"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000004"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000004"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000004"), UserName = "seller_daiphat",      Email = "daiphat.telecom@gmail.com",  Role = UserRole.USER,       FullName = "Nguyễn Đại Phát (Đại Phát Telecom)",Phone = "0912333002", Identity = "079087008888", Dob = new DateTime(1987, 3, 12, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 1000000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000005"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000005"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000005"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000005"), UserName = "bidder_dai_gia",      Email = "quanidol6224@gmail.com",     Role = UserRole.USER,       FullName = "Phạm Hoàng Nam (Đầu Tư BĐS)",      Phone = "0988777003", Identity = "001080007777", Dob = new DateTime(1980, 7, 8, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 5000000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000006"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000006"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000006"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000006"), UserName = "bidder_kinh_doanh",  Email = "minhtri.bds@gmail.com",      Role = UserRole.USER,       FullName = "Vũ Minh Trí (Kinh Doanh)",         Phone = "0903444004", Identity = "079090006666", Dob = new DateTime(1990, 11, 25, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 2000000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000007"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000007"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000007"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000007"), UserName = "bidder_phong_thuy",  Email = "quangduc.fengshui@gmail.com",Role = UserRole.USER,       FullName = "Đặng Quang Đức (Phong Thủy Gia)",  Phone = "0935555005", Identity = "048083005555", Dob = new DateTime(1983, 9, 9, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 1000000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000011"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000011"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000011"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000011"), UserName = "bidder_alpha",       Email = "alpha.bidder@gmail.com",     Role = UserRole.USER,       FullName = "Hoàng Gia Bảo (Đấu Giá Viên Alpha)",Phone = "0981111222", Identity = "001095001111", Dob = new DateTime(1995, 2, 2, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 500000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000012"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000012"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000012"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000012"), UserName = "bidder_beta",        Email = "beta.bidder@gmail.com",      Role = UserRole.USER,       FullName = "Lê Anh Tuấn (Á Quân Thiếu Tiền)",  Phone = "0983333444", Identity = "001096002222", Dob = new DateTime(1996, 6, 6, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 12000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000013"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000013"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000013"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000013"), UserName = "bidder_moderate_funds", Email = "moderate@gmail.com",         Role = UserRole.USER,       FullName = "Trần Văn Cọc (Đấu Giá Viên Vừa Đủ Cọc)", Phone = "0984444555", Identity = "001097003333", Dob = new DateTime(1997, 7, 7, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 15000000m, Locked = 0m, HasPki = true },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000008"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000008"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000008"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000008"), UserName = "user_ekyc_pending",  Email = "thanhha.new@gmail.com",      Role = UserRole.USER,       FullName = "Bùi Thanh Hà",                     Phone = "0977111006", Identity = "001098004444", Dob = new DateTime(1998, 12, 1, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.PENDING_VERIFICATION, Available = 0m, Locked = 0m, HasPki = false },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000009"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000009"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000009"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000009"), UserName = "user_ekyc_rejected", Email = "vietcuong.fake@gmail.com",     Role = UserRole.USER,       FullName = "Ngô Việt Cường",                    Phone = "0944222007", Identity = "040095003333", Dob = new DateTime(1995, 4, 4, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.REJECTED, Available = 0m, Locked = 0m, HasPki = false },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000010"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000010"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000010"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000010"), UserName = "user_suspicious_bot", Email = "spambidder99@botmail.com",   Role = UserRole.USER,       FullName = "Bot Nghi Vấn Spam",                Phone = "0966000008", Identity = "001200002222", Dob = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 0m, Locked = 0m, HasPki = false },
            new DefaultAccountSeed { Id = Guid.Parse("11000000-0000-0000-0000-000000000014"), ProfileId = Guid.Parse("12000000-0000-0000-0000-000000000014"), WalletId = Guid.Parse("14000000-0000-0000-0000-000000000014"), SecurityId = Guid.Parse("13000000-0000-0000-0000-000000000014"), UserName = "nguyenquan",            Email = "nguyenquan06022004@gmail.com",Role = UserRole.USER,       FullName = "Nguyễn Nhật Quân",                      Phone = "0869192776", Identity = "082204016355", Dob = new DateTime(2004, 2, 6, 0, 0, 0, DateTimeKind.Utc), Status = VerificationStatus.VERIFIED, Available = 1000000000m, Locked = 0m, HasPki = true }
        };

    }

    private static async Task SeedAccountsProfilesAndWalletsAsync(TrustSimDbContext context, IServiceProvider? serviceProvider = null)
    {
        // Tự động nâng cấp các tài khoản đang lưu mã băm BCrypt cũ sang chuẩn ASP.NET Core Identity
        var legacyUsers = await context.UserAccounts
            .Where(u => u.PasswordHash != null && u.PasswordHash.StartsWith("$2"))
            .ToListAsync();
        if (legacyUsers.Count > 0)
        {
            foreach (var lu in legacyUsers)
            {
                lu.PasswordHash = DefaultPasswordHash;
            }
            await context.SaveChangesAsync();
        }

        // 2. Lấy danh mục RoleId chuẩn từ bảng Roles
        var roles = await context.Roles.ToListAsync();
        var roleDict = roles.ToDictionary(r => (r.NormalizedName ?? r.Name!).ToUpperInvariant(), r => r.Id);

        var usersData = GetDefaultAccounts();

        foreach (var u in usersData)
        {
            var isRealEmail = RealEmails.Contains(u.Email);
            var shouldSeedPinAndSignature = u.HasPki && !isRealEmail;

            var existingUser = await context.UserAccounts.FirstOrDefaultAsync(x => x.Id == u.Id || x.UserName == u.UserName || x.Email == u.Email);
            if (existingUser == null)
            {
                existingUser = new UserAccount
                {
                    Id = u.Id,
                    UserName = u.UserName,
                    NormalizedUserName = u.UserName.ToUpperInvariant(),
                    Email = u.Email,
                    NormalizedEmail = u.Email.ToUpperInvariant(),
                    PhoneNumber = u.Phone,
                    PhoneNumberConfirmed = true,
                    EmailConfirmed = true,
                    PasswordHash = DefaultPasswordHash,
                    TransactionPinHash = shouldSeedPinAndSignature ? DefaultSeedPinHash : null,
                    PinUpdatedAt = shouldSeedPinAndSignature ? DateTime.UtcNow : null,
                    SecurityStamp = Guid.NewGuid().ToString(),
                    ConcurrencyStamp = Guid.NewGuid().ToString(),
                    Role = u.Role,
                    IsActive = true
                };
                await context.UserAccounts.AddAsync(existingUser);
            }
            else
            {
                existingUser.Email = u.Email;
                existingUser.NormalizedEmail = u.Email.ToUpperInvariant();
                existingUser.PhoneNumber = u.Phone;
                existingUser.PhoneNumberConfirmed = true;
                existingUser.PasswordHash = DefaultPasswordHash;
                if (shouldSeedPinAndSignature && string.IsNullOrWhiteSpace(existingUser.TransactionPinHash))
                {
                    existingUser.TransactionPinHash = DefaultSeedPinHash;
                    existingUser.PinUpdatedAt = DateTime.UtcNow;
                }
                existingUser.Role = u.Role;
                existingUser.EmailConfirmed = true;
                var existingUserWallet = await context.Wallets.AsNoTracking().FirstOrDefaultAsync(w => w.UserAccountId == existingUser.Id);
                if (existingUserWallet == null || existingUserWallet.WalletStatus != WalletStatus.LOCKED)
                {
                    existingUser.IsActive = true;
                }
            }

            // Bù đắp UserProfile nếu chưa có
            var existingProfile = await context.UserProfiles.FirstOrDefaultAsync(p => p.Id == u.ProfileId || p.UserAccountId == existingUser.Id || p.IdentityNumber == u.Identity || p.PhoneNumber == u.Phone);
            if (existingProfile == null)
            {
                var profile = new UserProfile
                {
                    Id = u.ProfileId,
                    UserAccountId = existingUser.Id,
                    FullName = u.FullName,
                    DateOfBirth = u.Dob,
                    Email = u.Email,
                    PhoneNumber = u.Phone,
                    Address = u.Identity == "082204016355" ? "Tiền Giang / TP.HCM" : "Hà Nội / TP.HCM",
                    IdentityNumber = u.Identity,
                    AvatarImg = "https://assets.trustsim.vn/avatars/default.png",
                    VerificationStatus = u.Status,
                    IsActive = true
                };
                await context.UserProfiles.AddAsync(profile);
            }
            else
            {
                existingProfile.FullName = u.FullName;
                existingProfile.Email = u.Email;
                existingProfile.PhoneNumber = u.Phone;
                existingProfile.IdentityNumber = u.Identity;
                existingProfile.DateOfBirth = u.Dob;
                existingProfile.VerificationStatus = u.Status;
                existingProfile.UserAccountId = existingUser.Id;
            }

            // Bù đắp Wallet nếu chưa có
            var existingWallet = await context.Wallets.FirstOrDefaultAsync(w => w.Id == u.WalletId || w.UserAccountId == existingUser.Id);
            if (existingWallet == null)
            {
                var isFraudBot = u.UserName == "user_suspicious_bot";
                var wallet = new Wallet
                {
                    Id = u.WalletId,
                    UserAccountId = existingUser.Id,
                    AvailableBalance = u.Available,
                    LockedBalance = u.Locked,
                    WalletStatus = isFraudBot ? WalletStatus.LOCKED : WalletStatus.ACTIVE,
                    FrozenAt = isFraudBot ? DateTime.UtcNow : null,
                    FrozenReason = isFraudBot ? "[SEED_FRAUD_BOT] Tài khoản nghi vấn hành vi tự động / spam đấu giá." : null,
                    LockVersion = u.Locked > 0 ? 1 : 0,
                    IsActive = true
                };
                await context.Wallets.AddAsync(wallet);
            }
            else
            {
                // Chỉ đồng bộ số dư mẫu nếu ví chưa có lịch sử Sổ cái Kép để tránh làm lệch Snapshot khi khởi động lại
                var hasWalletEntries = await context.LedgerEntries.AnyAsync(e => e.WalletId == existingWallet.Id);
                if (!hasWalletEntries)
                {
                    existingWallet.AvailableBalance = u.Available;
                    existingWallet.LockedBalance = u.Locked;
                }

                if (u.UserName == "user_suspicious_bot" && existingWallet.WalletStatus == WalletStatus.FROZEN)
                {
                    existingWallet.WalletStatus = WalletStatus.LOCKED;
                    existingWallet.FrozenAt ??= DateTime.UtcNow;
                    existingWallet.FrozenReason ??= "[SEED_FRAUD_BOT] Tài khoản nghi vấn hành vi tự động / spam đấu giá.";
                }
                else if (u.UserName != "user_suspicious_bot"
                    && existingWallet.WalletStatus == WalletStatus.FROZEN
                    && !existingWallet.IsAdminFrozen
                    && !hasWalletEntries)
                {
                    var hasActiveBuyingObligation = await context.AuctionParticipants
                        .AnyAsync(p => p.UserAccountId == existingUser.Id
                            && p.Auction != null
                            && p.Auction.AuctionStatus == AuctionStatus.ACTIVE
                            && (p.Status == ParticipantStatus.REGISTERED || p.Status == ParticipantStatus.DEPOSIT_PAID))
                        || await context.AuctionResults
                        .AnyAsync(r => r.AuctionResultStatus == AuctionResultStatus.PENDING_PAYMENT
                            && r.Winner != null
                            && r.Winner.UserAccountId == existingUser.Id);
                    if (!hasActiveBuyingObligation)
                    {
                        existingWallet.WalletStatus = WalletStatus.ACTIVE;
                        existingWallet.FrozenAt = null;
                        existingWallet.FrozenReason = null;
                    }
                }
            }

            // Bù đắp UserSecurityProfile nếu cần (chỉ seed cho tài khoản email giả)
            if (shouldSeedPinAndSignature)
            {
                var existingSec = await context.UserSecurityProfiles.FirstOrDefaultAsync(s => s.Id == u.SecurityId || s.UserAccountId == existingUser.Id);
                if (existingSec == null)
                {
                    var sec = new UserSecurityProfile
                    {
                        Id = u.SecurityId,
                        UserAccountId = existingUser.Id,
                        SignatureName = $"Chữ ký mặc định ({u.UserName})",
                        HsmKeyLabel = $"u:{existingUser.Id.ToString("N")[..16]}:{u.SecurityId:N}",
                        KeyAlgorithm = "ECDSA-secp256r1",
                        RequireHandwrittenMatch = true,
                        BaselineSignatureStrokesJson = "[[{\"x\":0,\"y\":0.5},{\"x\":0.5,\"y\":0},{\"x\":1,\"y\":0.5}]]",
                        PublicKey = $"MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA_{u.UserName}...",
                        EncryptedPrivateKey = $"U2FsdGVkX1+v_{u.UserName}_EncryptedPrivateKey...",
                        KeyHash = DefaultPasswordHash,
                        KeyGeneratedAt = DateTime.UtcNow,
                        UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE,
                        IsActive = true
                    };
                    await context.UserSecurityProfiles.AddAsync(sec);
                }
                else
                {
                    existingSec.UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE;
                    existingSec.IsActive = true;
                    if (string.IsNullOrWhiteSpace(existingSec.HsmKeyLabel))
                    {
                        existingSec.HsmKeyLabel = $"u:{existingUser.Id.ToString("N")[..16]}:{existingSec.Id:N}";
                    }
                }
            }

            // NẠP VÀ ĐỒNG BỘ BẢNG user_role (IdentityUserRole<Guid>)
            var roleKey = u.Role.ToString().ToUpperInvariant();
            if (roleDict.TryGetValue(roleKey, out var roleId))
            {
                var existingUserRoles = await context.UserRoles.Where(ur => ur.UserId == existingUser.Id).ToListAsync();
                var hasTargetRole = existingUserRoles.Any(ur => ur.RoleId == roleId);
                var redundantRoles = existingUserRoles.Where(ur => ur.RoleId != roleId).ToList();

                if (redundantRoles.Count > 0)
                {
                    context.UserRoles.RemoveRange(redundantRoles);
                }

                if (!hasTargetRole)
                {
                    await context.UserRoles.AddAsync(new IdentityUserRole<Guid>
                    {
                        UserId = existingUser.Id,
                        RoleId = roleId
                    });
                }
            }
        }

        await context.SaveChangesAsync();

        // 3.1 Nạp chứng từ và mắt xích chuỗi khối Sổ cái Kép (Double-Entry Ledger Hash Chain) cho các số dư khởi tạo
        await SeedInitialLedgerJournalsAndEntriesAsync(context, usersData, serviceProvider);

        await SeedDefaultIdentityVerificationsAsync(context);
    }

    internal static async Task SeedDefaultIdentityVerificationsAsync(TrustSimDbContext context, bool onlyMissing = false)
    {
        var usersData = GetDefaultAccounts();
        // Identity Verifications
        var adminId = Guid.Parse("11000000-0000-0000-0000-000000000001");
        if (onlyMissing || !await context.IdentityVerifications.AnyAsync())
        {
            var profile3 = Guid.Parse("12000000-0000-0000-0000-000000000003");
            var profile8 = Guid.Parse("12000000-0000-0000-0000-000000000008");
            var profile9 = Guid.Parse("12000000-0000-0000-0000-000000000009");

            var ivs = new List<IdentityVerification>
            {
                new()
                {
                    Id = Guid.Parse("15000000-0000-0000-0000-000000000001"),
                    UserProfileId = profile3,
                    VerifiedByUserId = adminId,
                    FrontIdCardUrl = "https://storage.trustsim.vn/ekyc/front_001.jpg",
                    BackIdCardUrl = "https://storage.trustsim.vn/ekyc/back_001.jpg",
                    FaceSelfieUrl = "https://storage.trustsim.vn/ekyc/selfie_001.jpg",
                    FaceSimilarityScore = 99.2f,
                    OcrRawData = "{\n  \"extractedInfo\": {\n    \"identityNumber\": \"001085009999\",\n    \"fullName\": \"TRẦN PHÚ QUÝ\",\n    \"dateOfBirth\": \"20/10/1985\",\n    \"gender\": \"Nam\",\n    \"nationality\": \"Việt Nam\",\n    \"placeOfOrigin\": \"Hà Nội\",\n    \"placeOfResidence\": \"Hà Nội\",\n    \"expiryDate\": \"20/10/2035\"\n  },\n  \"confidenceScore\": 99.2,\n  \"totalLinesDetected\": 8,\n  \"detectedLines\": [\n    \"CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM\",\n    \"CĂN CƯỚC CÔNG DÂN\",\n    \"Số / No.: 001085009999\",\n    \"Họ và tên / Full name:\",\n    \"TRẦN PHÚ QUÝ\",\n    \"Ngày sinh: 20/10/1985\",\n    \"Giới tính: Nam\",\n    \"Quốc tịch: Việt Nam\"\n  ]\n}",
                    VerificationMethod = "AUTOMATED_AWS_REKOGNITION",
                    VerificationStatus = VerificationStatus.VERIFIED,
                    SubmittedAt = DateTime.UtcNow.AddDays(-10),
                    VerifiedAt = DateTime.UtcNow.AddDays(-10)
                },
                new()
                {
                    Id = Guid.Parse("15000000-0000-0000-0000-000000000002"),
                    UserProfileId = profile8,
                    VerifiedByUserId = null,
                    FrontIdCardUrl = "https://storage.trustsim.vn/ekyc/front_008.jpg",
                    BackIdCardUrl = "https://storage.trustsim.vn/ekyc/back_008.jpg",
                    FaceSelfieUrl = "https://storage.trustsim.vn/ekyc/selfie_008.jpg",
                    FaceSimilarityScore = 78.5f,
                    OcrRawData = "{\n  \"extractedInfo\": {\n    \"identityNumber\": \"001098004444\",\n    \"fullName\": \"BÙI THANH HÀ\",\n    \"dateOfBirth\": \"01/12/1998\",\n    \"gender\": \"Nữ\",\n    \"nationality\": \"Việt Nam\",\n    \"placeOfOrigin\": \"Hà Nội\",\n    \"placeOfResidence\": \"Hà Nội\",\n    \"expiryDate\": \"01/12/2038\"\n  },\n  \"confidenceScore\": 78.5,\n  \"totalLinesDetected\": 8,\n  \"detectedLines\": [\n    \"CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM\",\n    \"CĂN CƯỚC CÔNG DÂN\",\n    \"Số / No.: 001098004444\",\n    \"Họ và tên / Full name:\",\n    \"BÙI THANH HÀ\",\n    \"Ngày sinh: 01/12/1998\",\n    \"Giới tính: Nữ\",\n    \"Quốc tịch: Việt Nam\"\n  ]\n}",
                    VerificationMethod = "MANUAL_ADMIN_REVIEW",
                    VerificationStatus = VerificationStatus.PENDING_VERIFICATION,
                    SubmittedAt = DateTime.UtcNow.AddHours(-2)
                },
                new()
                {
                    Id = Guid.Parse("15000000-0000-0000-0000-000000000003"),
                    UserProfileId = profile9,
                    VerifiedByUserId = adminId,
                    FrontIdCardUrl = "https://storage.trustsim.vn/ekyc/front_009.jpg",
                    BackIdCardUrl = "https://storage.trustsim.vn/ekyc/back_009.jpg",
                    FaceSelfieUrl = "https://storage.trustsim.vn/ekyc/selfie_009.jpg",
                    FaceSimilarityScore = 42.0f,
                    OcrRawData = "{\n  \"extractedInfo\": {\n    \"identityNumber\": \"040095003333\",\n    \"fullName\": \"NGÔ VIỆT CƯỜNG\",\n    \"dateOfBirth\": \"04/04/1995\",\n    \"gender\": \"Nam\",\n    \"nationality\": \"Việt Nam\",\n    \"placeOfOrigin\": \"Nghệ An\",\n    \"placeOfResidence\": \"Nghệ An\",\n    \"expiryDate\": \"04/04/2035\"\n  },\n  \"confidenceScore\": 42.0,\n  \"totalLinesDetected\": 8,\n  \"detectedLines\": [\n    \"CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM\",\n    \"CĂN CƯỚC CÔNG DÂN\",\n    \"Số / No.: 040095003333\",\n    \"Họ và tên / Full name:\",\n    \"NGÔ VIỆT CƯỜNG\",\n    \"Ngày sinh: 04/04/1995\",\n    \"Giới tính: Nam\",\n    \"Quốc tịch: Việt Nam\"\n  ]\n}",
                    VerificationMethod = "AUTOMATED_AWS_REKOGNITION",
                    VerificationStatus = VerificationStatus.REJECTED,
                    SubmittedAt = DateTime.UtcNow.AddDays(-3),
                    VerifiedAt = DateTime.UtcNow.AddDays(-3),
                    RejectionReason = "Ảnh chụp khuôn mặt không khớp với ảnh trên CCCD (Độ tương đồng 42% < 85%)"
                }
            };
            foreach (var verification in ivs)
            {
                if (onlyMissing && (await context.IdentityVerifications.IgnoreQueryFilters().AnyAsync(iv =>
                        iv.UserProfileId == verification.UserProfileId || iv.Id == verification.Id)
                    || !await context.UserProfiles.AnyAsync(p => p.Id == verification.UserProfileId
                        && p.VerificationStatus == verification.VerificationStatus)))
                    continue;
                context.IdentityVerifications.Add(verification);
            }
            await context.SaveChangesAsync();
        }

        // Bổ sung IdentityVerification cho tất cả các tài khoản VERIFIED còn thiếu
        foreach (var u in usersData)
        {
            if ((VerificationStatus)u.Status == VerificationStatus.VERIFIED)
            {
                var profile = onlyMissing
                    ? await context.UserProfiles.SingleOrDefaultAsync(p => p.UserAccountId == u.Id)
                    : await context.UserProfiles.FirstOrDefaultAsync(p => p.Id == u.ProfileId || p.IdentityNumber == u.Identity || p.PhoneNumber == u.Phone);
                if (onlyMissing && (profile == null || profile.VerificationStatus != VerificationStatus.VERIFIED
                    || await context.IdentityVerifications.IgnoreQueryFilters().AnyAsync(iv => iv.UserProfileId == profile.Id)))
                    continue;
                var pId = profile?.Id ?? u.ProfileId;
                var existingIv = await context.IdentityVerifications.FirstOrDefaultAsync(iv => iv.UserProfileId == pId);
                var origin = u.Identity == "082204016355" ? "Tiền Giang" : "Việt Nam";
                if (existingIv == null)
                {
                    await context.IdentityVerifications.AddAsync(new IdentityVerification
                    {
                        Id = Guid.NewGuid(),
                        UserProfileId = pId,
                        VerifiedByUserId = adminId,
                        FrontIdCardUrl = $"https://storage.trustsim.vn/ekyc/front_{u.UserName}.jpg",
                        BackIdCardUrl = $"https://storage.trustsim.vn/ekyc/back_{u.UserName}.jpg",
                        FaceSelfieUrl = $"https://storage.trustsim.vn/ekyc/selfie_{u.UserName}.jpg",
                        FaceSimilarityScore = 98.8f,
                        OcrRawData = $"{{\n  \"extractedInfo\": {{\n    \"identityNumber\": \"{u.Identity}\",\n    \"fullName\": \"{u.FullName}\",\n    \"dateOfBirth\": \"{((DateTime)u.Dob):dd/MM/yyyy}\",\n    \"gender\": \"Nam\",\n    \"nationality\": \"Việt Nam\",\n    \"placeOfOrigin\": \"{origin}\",\n    \"placeOfResidence\": \"{origin}\"\n  }},\n  \"confidenceScore\": 98.8\n}}",
                        VerificationMethod = "AUTOMATED_AWS_REKOGNITION",
                        VerificationStatus = VerificationStatus.VERIFIED,
                        SubmittedAt = DateTime.UtcNow.AddDays(-10),
                        VerifiedAt = DateTime.UtcNow.AddDays(-10)
                    });
                }
                else
                {
                    existingIv.VerificationStatus = VerificationStatus.VERIFIED;
                    existingIv.VerifiedAt ??= DateTime.UtcNow.AddDays(-10);
                    existingIv.OcrRawData = $"{{\n  \"extractedInfo\": {{\n    \"identityNumber\": \"{u.Identity}\",\n    \"fullName\": \"{u.FullName}\",\n    \"dateOfBirth\": \"{((DateTime)u.Dob):dd/MM/yyyy}\",\n    \"gender\": \"Nam\",\n    \"nationality\": \"Việt Nam\",\n    \"placeOfOrigin\": \"{origin}\",\n    \"placeOfResidence\": \"{origin}\"\n  }},\n  \"confidenceScore\": 98.8\n}}";
                }
            }
        }
        await context.SaveChangesAsync();
    }

    private static IFinancialSigningService ResolveSigningService(IServiceProvider? serviceProvider)
        => serviceProvider?.GetService<IFinancialSigningService>()
           ?? new EcdsaFinancialSigningService(NullLogger<EcdsaFinancialSigningService>.Instance);

    /// <summary>
    /// Tạo và ký số một chứng từ Sổ cái Kép gồm 2 bút toán (Debit/Credit), đồng thời cập nhật trạng thái mắt xích Hash Chain.
    /// </summary>
    private static async Task<(LedgerJournal Journal, long NextSequence, string NextPrevHash)> AppendSignedDoubleEntryJournalAsync(
        TrustSimDbContext context,
        IFinancialSigningService signingService,
        long currentSequence,
        string currentPrevHash,
        LedgerTransactionType transactionType,
        string journalCode,
        string referenceType,
        Guid referenceId,
        string? idempotencyKey,
        string description,
        decimal amount,
        DateTime postedAt,
        FinancialAccountType debitAccount,
        Guid? debitWalletId,
        string debitDescription,
        FinancialAccountType creditAccount,
        Guid? creditWalletId,
        string creditDescription)
    {
        var journalId = Guid.NewGuid();
        var journal = new LedgerJournal
        {
            Id = journalId,
            JournalCode = journalCode,
            TransactionType = transactionType,
            ReferenceType = referenceType,
            ReferenceId = referenceId,
            IdempotencyKey = idempotencyKey,
            Description = description,
            TotalAmount = amount,
            Status = JournalStatus.POSTED,
            PostedAt = postedAt
        };

        var specs = new[]
        {
            (Account: debitAccount, Type: LedgerEntryType.DEBIT, WalletId: debitWalletId, Desc: debitDescription),
            (Account: creditAccount, Type: LedgerEntryType.CREDIT, WalletId: creditWalletId, Desc: creditDescription)
        };

        var createdEntries = new List<LedgerEntry>(2);
        foreach (var spec in specs)
        {
            currentSequence++;
            var payload = LedgerHashHelper.BuildEntryPayload(
                currentSequence,
                journalId,
                spec.Account,
                spec.Type,
                amount,
                spec.WalletId,
                currentPrevHash,
                postedAt);
            var entryHash = LedgerHashHelper.ComputeSha256Hex(payload);
            var signature = await signingService.SignHashAsync(entryHash);

            var entry = new LedgerEntry
            {
                Id = Guid.NewGuid(),
                JournalId = journalId,
                WalletId = spec.WalletId,
                AccountType = spec.Account,
                EntryType = spec.Type,
                Amount = amount,
                SequenceNumber = currentSequence,
                PrevHash = currentPrevHash,
                EntryHash = entryHash,
                Signature = signature,
                CreatedAt = postedAt,
                Description = spec.Desc
            };

            createdEntries.Add(entry);
            journal.Entries.Add(entry);
            currentPrevHash = entryHash;
        }

        var journalPayload = $"{journal.JournalCode}:{journal.TransactionType}:{journal.TotalAmount.ToString("F2", CultureInfo.InvariantCulture)}:{journal.PostedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.ffffffZ}:{createdEntries.Count}";
        journal.SignedHash = await signingService.SignHashAsync(LedgerHashHelper.ComputeSha256Hex(journalPayload));

        await context.LedgerJournals.AddAsync(journal);
        await context.LedgerEntries.AddRangeAsync(createdEntries);

        return (journal, currentSequence, currentPrevHash);
    }

    // ─────────────────────────────────────────────────────────────
    //  3.1. Level 1: Khởi tạo Chứng từ & Sổ cái Kép (Ledger Hash Chain)
    // ─────────────────────────────────────────────────────────────
    private static async Task SeedInitialLedgerJournalsAndEntriesAsync(
        TrustSimDbContext context,
        IEnumerable<dynamic> usersData,
        IServiceProvider? serviceProvider = null)
    {
        var signingService = ResolveSigningService(serviceProvider);

        // Self-Healing: Đối soát và tự động tái ký lại các bản ghi seed cũ nếu chữ ký không khớp với Master Key hiện tại của HSM
        var existingSeedJournals = await context.LedgerJournals
            .Include(j => j.Entries)
            .Where(j => j.ReferenceType == "SeedInitialBalance" || j.JournalCode.StartsWith("JRN-SEED-LOCK-"))
            .ToListAsync();

        if (existingSeedJournals.Count > 0)
        {
            var needsSave = false;
            foreach (var sj in existingSeedJournals)
            {
                foreach (var entry in sj.Entries)
                {
                    var isValid = await signingService.VerifySignatureAsync(entry.EntryHash, entry.Signature);
                    if (!isValid)
                    {
                        entry.Signature = await signingService.SignHashAsync(entry.EntryHash);
                        needsSave = true;
                    }
                }

                var journalPayload = $"{sj.JournalCode}:{sj.TransactionType}:{sj.TotalAmount.ToString("F2", CultureInfo.InvariantCulture)}:{sj.PostedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.ffffffZ}:{sj.Entries.Count}";
                var expectedJournalHash = LedgerHashHelper.ComputeSha256Hex(journalPayload);
                var isJournalSigValid = !string.IsNullOrWhiteSpace(sj.SignedHash) && await signingService.VerifySignatureAsync(expectedJournalHash, sj.SignedHash);
                if (!isJournalSigValid)
                {
                    sj.SignedHash = await signingService.SignHashAsync(expectedJournalHash);
                    needsSave = true;
                }
            }

            if (needsSave)
            {
                await context.SaveChangesAsync();
                Console.WriteLine("[DbSeeder] 🔄 Đã tự động đồng bộ (Self-Healing Re-sign) chữ ký số các bản ghi Seed sang Master Key của HSM.");
            }
        }

        // Tìm mắt xích LedgerEntry cuối cùng trong DB để nối chuỗi tiếp
        var lastEntry = await context.LedgerEntries.OrderByDescending(e => e.SequenceNumber).FirstOrDefaultAsync();
        var currentSequence = lastEntry?.SequenceNumber ?? 0L;
        var currentPrevHash = lastEntry?.EntryHash ?? LedgerHashHelper.GenesisPrevHash;

        foreach (var u in usersData)
        {
            decimal available = u.Available;
            if (available <= 0) continue;

            Guid walletId = u.WalletId;
            string userName = u.UserName;
            string fullName = u.FullName;
            Guid uId = u.Id;
            string uEmail = u.Email;

            var actualUser = await context.UserAccounts.FirstOrDefaultAsync(x => x.Id == uId || x.UserName == userName || x.Email == uEmail);
            if (actualUser != null)
            {
                var actualWallet = await context.Wallets.FirstOrDefaultAsync(w => w.UserAccountId == actualUser.Id);
                if (actualWallet != null) walletId = actualWallet.Id;
            }

            // Kiểm tra xem đã có LedgerEntry nạp tiền khởi tạo cho ví này chưa
            var hasExistingEntries = await context.LedgerEntries.AnyAsync(e => e.WalletId == walletId && e.AccountType == FinancialAccountType.USER_AVAILABLE);
            if (hasExistingEntries) continue;

            var now = new DateTime((DateTime.UtcNow.AddDays(-30).Ticks / 10) * 10, DateTimeKind.Utc);
            (_, currentSequence, currentPrevHash) = await AppendSignedDoubleEntryJournalAsync(
                context,
                signingService,
                currentSequence,
                currentPrevHash,
                LedgerTransactionType.TOP_UP,
                $"JRN-INIT-{userName.ToUpperInvariant()}",
                "SeedInitialBalance",
                walletId,
                idempotencyKey: null,
                $"Nạp số dư khởi tạo cho ví {fullName} ({userName})",
                available,
                now,
                FinancialAccountType.EXTERNAL_GATEWAY_CLEARING,
                null,
                $"Đối ứng nạp SePay khởi tạo {userName}",
                FinancialAccountType.USER_AVAILABLE,
                walletId,
                $"Cộng số dư khả dụng khởi tạo {userName}");

            await context.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Khóa cọc cam kết bán cho các phiên đấu giá mẫu có cấu hình SellerDepositAmount &gt; 0,
    /// bảo đảm đồng bộ giữa ví người bán, lịch sử giao dịch và Sổ cái Kép khi phiên kết thúc/hoàn cọc.
    /// </summary>
    private static async Task SeedSellerListingDepositLocksAsync(
        TrustSimDbContext context,
        IServiceProvider? serviceProvider = null)
    {
        var seededAuctionIds = new[]
        {
            Guid.Parse("31000000-0000-0000-0000-000000000001"),
            Guid.Parse("31000000-0000-0000-0000-000000000002"),
            Guid.Parse("31000000-0000-0000-0000-000000000003"),
            Guid.Parse("31000000-0000-0000-0000-000000000004"),
            Guid.Parse("31000000-0000-0000-0000-000000000006")
        };

        var auctions = await context.Auctions
            .Include(a => a.AuctionRule)
            .Where(a => seededAuctionIds.Contains(a.Id) && a.AuctionRule != null && a.AuctionRule.SellerDepositAmount > 0)
            .OrderBy(a => a.AuctionCode)
            .ToListAsync();

        if (auctions.Count == 0) return;

        var signingService = ResolveSigningService(serviceProvider);
        var lastEntry = await context.LedgerEntries.OrderByDescending(e => e.SequenceNumber).FirstOrDefaultAsync();
        var currentSequence = lastEntry?.SequenceNumber ?? 0L;
        var currentPrevHash = lastEntry?.EntryHash ?? LedgerHashHelper.GenesisPrevHash;

        foreach (var auction in auctions)
        {
            var sellerDeposit = auction.AuctionRule!.SellerDepositAmount;
            var lockKey = $"SELLER-LOCK-{auction.Id}";

            var alreadyHandled = await context.LedgerJournals.AnyAsync(
                j => j.IdempotencyKey == lockKey || j.IdempotencyKey == $"SELLER-REL-{auction.Id}");
            if (alreadyHandled) continue;

            var sellerWallet = await context.Wallets.FirstOrDefaultAsync(w => w.UserAccountId == auction.AuthorId);
            if (sellerWallet == null || sellerWallet.AvailableBalance < sellerDeposit) continue;

            var lockTime = new DateTime((DateTime.UtcNow.AddDays(-1).Ticks / 10) * 10, DateTimeKind.Utc);
            LedgerJournal lockJournal;
            (lockJournal, currentSequence, currentPrevHash) = await AppendSignedDoubleEntryJournalAsync(
                context,
                signingService,
                currentSequence,
                currentPrevHash,
                LedgerTransactionType.SELLER_LISTING_DEPOSIT_LOCK,
                $"JRN-SEED-LOCK-{auction.AuctionCode}",
                "Auction",
                auction.Id,
                lockKey,
                $"Khóa cọc cam kết bán cho phiên đấu giá #{auction.Id}",
                sellerDeposit,
                lockTime,
                FinancialAccountType.USER_AVAILABLE,
                sellerWallet.Id,
                $"Khóa cọc Người bán cam kết giao SIM cho phiên #{auction.Id}",
                FinancialAccountType.USER_LOCKED,
                sellerWallet.Id,
                "Ghi có cọc cam kết bán vào số dư phong tỏa");

            var balanceBefore = sellerWallet.AvailableBalance;
            sellerWallet.AvailableBalance -= sellerDeposit;
            sellerWallet.LockedBalance += sellerDeposit;
            sellerWallet.LockVersion++;

            var depositTx = new AuctionTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = sellerWallet.Id,
                AuctionId = auction.Id,
                AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_LOCK,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = sellerDeposit,
                BalanceBefore = balanceBefore,
                BalanceAfter = sellerWallet.AvailableBalance,
                LedgerJournalId = lockJournal.Id,
                JournalCode = lockJournal.JournalCode,
                CreatedAt = lockTime,
                CompletedAt = lockTime
            };

            await context.AuctionTransactions.AddAsync(depositTx);
            await context.SaveChangesAsync();
        }
    }

    // ─────────────────────────────────────────────────────────────
    //  4. Level 2 & 3: Kho SIM, Phân loại & Quyền sở hữu
    // ─────────────────────────────────────────────────────────────
    internal static async Task SeedSimsAndOwnershipsAsync(TrustSimDbContext context, bool onlyMissing = false)
    {
        var defaultPrefix = await context.PhonePrefixes.Select(p => p.Id).FirstOrDefaultAsync();
        var pr098 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "098"))?.Id ?? defaultPrefix;
        var pr097 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "097"))?.Id ?? defaultPrefix;
        var pr096 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "096"))?.Id ?? defaultPrefix;
        var pr086 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "086"))?.Id ?? defaultPrefix;
        var pr033 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "033"))?.Id ?? defaultPrefix;
        var pr091 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "091"))?.Id ?? defaultPrefix;
        var pr088 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "088"))?.Id ?? defaultPrefix;
        var pr090 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "090"))?.Id ?? defaultPrefix;
        var pr079 = (await context.PhonePrefixes.FirstOrDefaultAsync(p => p.PrefixValue == "079"))?.Id ?? defaultPrefix;

        var rhythmsByValue = await context.FormatRhythms
            .Where(r => r.IsActive)
            .ToDictionaryAsync(r => r.Value, r => r.Id, StringComparer.OrdinalIgnoreCase);
        var defaultRhythm = rhythmsByValue.TryGetValue("3.3.4", out var r334Id)
            ? r334Id
            : rhythmsByValue.Values.FirstOrDefault();

        var categoriesByCode = await context.SimCategories
            .Where(c => c.IsActive)
            .ToDictionaryAsync(c => c.CategoryCode, c => c.Id, StringComparer.OrdinalIgnoreCase);

        var extractor = new SimFeatureExtractor(context);

        var sellerPhuQuy = Guid.Parse("11000000-0000-0000-0000-000000000003");
        var sellerDaiPhat = Guid.Parse("11000000-0000-0000-0000-000000000004");
        var userNguyenQuan = Guid.Parse("11000000-0000-0000-0000-000000000014");

        var simDefinitions = new[]
        {
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000001"), Phone = "0988888888", Price = 1800000000m, Status = SimStatus.IN_AUCTION,  Prefix = pr098, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000002"), Phone = "0909999999", Price = 550000000m,  Status = SimStatus.TRANSFERRED, Prefix = pr090, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000003"), Phone = "0912345678", Price = 105000000m,  Status = SimStatus.IN_AUCTION,  Prefix = pr091, Seller = sellerDaiPhat },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000004"), Phone = "0888686868", Price = 72000000m,   Status = SimStatus.IN_AUCTION,  Prefix = pr088, Seller = sellerDaiPhat },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000005"), Phone = "0797979799", Price = 35000000m,   Status = SimStatus.AVAILABLE,   Prefix = pr079, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000006"), Phone = "0966668888", Price = 120000000m,  Status = SimStatus.TRANSFERRED, Prefix = pr096, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000007"), Phone = "0986868686", Price = 2200000000m, Status = SimStatus.IN_AUCTION,  Prefix = pr098, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000008"), Phone = "0869192776", Price = 450000m,     Status = SimStatus.AVAILABLE,   Prefix = pr086, Seller = userNguyenQuan },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000009"), Phone = "0903123678", Price = 2500000m,    Status = SimStatus.AVAILABLE,   Prefix = pr090, Seller = sellerDaiPhat },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000010"), Phone = "0977889900", Price = 8500000m,    Status = SimStatus.AVAILABLE,   Prefix = pr097, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000011"), Phone = "0339393939", Price = 18000000m,   Status = SimStatus.AVAILABLE,   Prefix = pr033, Seller = sellerPhuQuy },

            // SIMs mới thêm có sẵn (AVAILABLE) & đã xác minh đầy đủ cho 2 Seller để test tạo phiên đấu giá
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000012"), Phone = "0989999999", Price = 1200000000m, Status = SimStatus.AVAILABLE,   Prefix = pr098, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000013"), Phone = "0908888888", Price = 1500000000m, Status = SimStatus.AVAILABLE,   Prefix = pr090, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000014"), Phone = "0918888999", Price = 95000000m,   Status = SimStatus.AVAILABLE,   Prefix = pr091, Seller = sellerDaiPhat },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000015"), Phone = "0886668888", Price = 180000000m,  Status = SimStatus.AVAILABLE,   Prefix = pr088, Seller = sellerDaiPhat },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000016"), Phone = "0799998888", Price = 250000000m,  Status = SimStatus.AVAILABLE,   Prefix = pr079, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000017"), Phone = "0338889999", Price = 75000000m,   Status = SimStatus.AVAILABLE,   Prefix = pr033, Seller = sellerDaiPhat },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000018"), Phone = "0868888888", Price = 990000000m,  Status = SimStatus.AVAILABLE,   Prefix = pr086, Seller = sellerPhuQuy },
            new { Id = Guid.Parse("21000000-0000-0000-0000-000000000019"), Phone = "0987654321", Price = 350000000m,  Status = SimStatus.AVAILABLE,   Prefix = pr098, Seller = sellerDaiPhat },
        };

        foreach (var def in simDefinitions)
        {
            // Demo backfill preserves existing SIM prices, classifications and ownership history.
            if (onlyMissing && await context.SimNumbers.IgnoreQueryFilters().AnyAsync(s => s.Id == def.Id || s.PhoneNumber == def.Phone))
                continue;
            var extracted = extractor.ExtractFeatures(def.Phone);
            var optimalRhythmId = rhythmsByValue.TryGetValue(extracted.SelectedRhythmValue, out var matchedRhythmId)
                ? matchedRhythmId
                : defaultRhythm;

            var sim = await context.SimNumbers.FirstOrDefaultAsync(s => s.PhoneNumber == def.Phone);
            if (sim == null)
            {
                sim = new SimNumber
                {
                    Id = def.Id,
                    PhoneNumber = def.Phone,
                    Price = def.Price,
                    SimStatus = def.Status,
                    PhonePrefixId = def.Prefix,
                    FormatRhythmId = optimalRhythmId
                };
                await context.SimNumbers.AddAsync(sim);
            }
            else
            {
                sim.PhonePrefixId = def.Prefix;
                sim.FormatRhythmId = optimalRhythmId;

                // Nếu SIM đã hoàn tất chuyển nhượng thực tế thì giữ nguyên trạng thái SIM
                var hasCompletedTrade = await context.TradeTransactions.AnyAsync(t => t.SimNumberId == sim.Id && t.TradeTransactionStatus == TradeTransactionStatus.Completed);
                if (!hasCompletedTrade)
                {
                    sim.SimStatus = def.Status;
                    sim.Price = def.Price;
                }
            }

            // Đồng bộ chuẩn SimCategoryMappings theo đúng tổ hợp tối ưu tách được từ PatternRegex
            var existingMappings = await context.SimCategoryMappings
                .Where(m => m.SimNumberId == sim.Id)
                .ToListAsync();

            var desiredMappings = new Dictionary<Guid, float>();
            foreach (var catFeat in extracted.DetectedCategories)
            {
                if (categoriesByCode.TryGetValue(catFeat.CategoryCode, out var catId) && !desiredMappings.ContainsKey(catId))
                {
                    desiredMappings[catId] = catFeat.ScoreContribution > 0 ? catFeat.ScoreContribution : 1.0f;
                }
            }

            foreach (var oldMap in existingMappings)
            {
                if (desiredMappings.TryGetValue(oldMap.SimCategoryId, out var newScore))
                {
                    oldMap.ScoreContribution = newScore;
                    desiredMappings.Remove(oldMap.SimCategoryId);
                }
                else
                {
                    context.SimCategoryMappings.Remove(oldMap);
                }
            }

            foreach (var kvp in desiredMappings)
            {
                await context.SimCategoryMappings.AddAsync(new SimCategoryMapping
                {
                    Id = Guid.NewGuid(),
                    SimNumberId = sim.Id,
                    SimCategoryId = kvp.Key,
                    ScoreContribution = kvp.Value
                });
            }

            var hasTransferredOwnership = await context.SimOwnerships.AnyAsync(o =>
                o.SimNumberId == sim.Id &&
                o.UserAccountId != def.Seller &&
                o.AcquistionType == AcquistionType.AUCTION_TRANSFER &&
                o.OwnershipStatus == OwnershipStatus.ACTIVE);

            var ownership = await context.SimOwnerships.FirstOrDefaultAsync(o => o.SimNumberId == sim.Id && o.UserAccountId == def.Seller);
            if (hasTransferredOwnership)
            {
                // SIM đã được chuyển nhượng thành công cho người mua mới trong giao dịch đấu giá
                // Giữ nguyên trạng thái của chủ cũ là ENDED và không reset lại ACTIVE
                if (ownership != null)
                {
                    ownership.OwnershipStatus = OwnershipStatus.ENDED;
                }
            }
            else
            {
                if (ownership == null)
                {
                    var otherActive = await context.SimOwnerships.FirstOrDefaultAsync(o => o.SimNumberId == sim.Id && o.OwnershipStatus == OwnershipStatus.ACTIVE && o.UserAccountId != def.Seller);
                    if (otherActive != null)
                    {
                        otherActive.OwnershipStatus = OwnershipStatus.ENDED;
                    }

                    ownership = new SimOwnership
                    {
                        Id = Guid.NewGuid(),
                        UserAccountId = def.Seller,
                        SimNumberId = sim.Id,
                        OwnershipStatus = OwnershipStatus.ACTIVE,
                        AcquistionType = AcquistionType.INITIAL_VERIFICATION
                    };
                    await context.SimOwnerships.AddAsync(ownership);
                }
                else
                {
                    ownership.OwnershipStatus = OwnershipStatus.ACTIVE;
                }
            }

            if (ownership != null)
            {
                var verification = await context.SimVerifications.FirstOrDefaultAsync(v => v.SimOwnershipId == ownership.Id);
                if (verification == null)
                {
                    verification = new SimVerification
                    {
                        Id = Guid.NewGuid(),
                        SimOwnershipId = ownership.Id,
                        VerificationStatus = VerificationStatus.VERIFIED,
                        RequestedAt = DateTime.UtcNow.AddDays(-10),
                        VerifiedAt = DateTime.UtcNow.AddDays(-10)
                    };
                    await context.SimVerifications.AddAsync(verification);
                }
                else
                {
                    verification.VerificationStatus = VerificationStatus.VERIFIED;
                }
            }
        }

        await context.SaveChangesAsync();
    }

    // ─────────────────────────────────────────────────────────────
    //  5. Level 3 & 4: Tri thức RAG & Lịch sử Định giá AI
    // ─────────────────────────────────────────────────────────────
    private static async Task SeedAiValuationAndRagDocumentsAsync(TrustSimDbContext context, IServiceProvider? serviceProvider = null)
    {
        // 1. Documents Kho tri thức RAG (d1000000-...)
        // Chỉ seed 2 tài liệu mẫu khi bảng documents còn trống để tôn trọng thao tác xóa cứng của Admin.
        var doc1Id = Guid.Parse("d1000000-0000-0000-0000-000000000001");
        var doc2Id = Guid.Parse("d1000000-0000-0000-0000-000000000002");

        if (!await context.Documents.AnyAsync())
        {
            var ragDocs = new List<Document>
            {
                new()
                {
                    Id = doc1Id,
                    DocumentName = "Định Giá Sim Cho AI",
                    LinkUrl = "https://docs.google.com/document/d/1_dvURkshUfTtUMLzpLTX-HwTqhT3GNVBqZ5yOQPBK_c/edit?tab=t.0",
                    DocumentType = DocumentType.PRICING_GUIDELINE,
                    Status = DocumentStatus.PENDING
                },
                new()
                {
                    Id = doc2Id,
                    DocumentName = "Tài Liệu RAG Sim Phong Thủy",
                    LinkUrl = "https://docs.google.com/document/d/1thrdHxxrJZANJoRg_mKY0C9daWMKh1YxCTTDFIpcgtc/edit?tab=t.0",
                    DocumentType = DocumentType.FENG_SHUI_RULE,
                    Status = DocumentStatus.PENDING
                }
            };

            await context.Documents.AddRangeAsync(ragDocs);
            await context.SaveChangesAsync();
        }

        // 2. Tự động kích hoạt Ingestion Pipeline thực tế nếu tài liệu mặc định còn tồn tại nhưng chưa có chunks
        if (serviceProvider != null)
        {
            try
            {
                var ingestionService = serviceProvider.GetService<IDocumentIngestionService>();
                if (ingestionService != null)
                {
                    var hasDoc1 = await context.Documents.AnyAsync(d => d.Id == doc1Id);
                    if (hasDoc1 && !await context.DocumentChunks.AnyAsync(c => c.DocumentId == doc1Id))
                    {
                        await ingestionService.IngestDocumentAsync(doc1Id, CancellationToken.None);
                    }

                    var hasDoc2 = await context.Documents.AnyAsync(d => d.Id == doc2Id);
                    if (hasDoc2 && !await context.DocumentChunks.AnyAsync(c => c.DocumentId == doc2Id))
                    {
                        await ingestionService.IngestDocumentAsync(doc2Id, CancellationToken.None);
                    }
                }
            }
            catch
            {
                // Bỏ qua lỗi kết nối mạng trong quá trình seed khởi động nếu không có internet
            }
        }

        // 3. SimValuations Mẫu (v1000000-...)
        if (!await context.SimValuations.AnyAsync())
        {
            var sim1Id = Guid.Parse("21000000-0000-0000-0000-000000000001"); // 0988888888
            var sim2Id = Guid.Parse("21000000-0000-0000-0000-000000000002"); // 0909999999
            var sim3Id = Guid.Parse("21000000-0000-0000-0000-000000000003"); // 0912345678
            var sim4Id = Guid.Parse("21000000-0000-0000-0000-000000000004"); // 0888686868
            var sim5Id = Guid.Parse("21000000-0000-0000-0000-000000000005"); // 0797979799
            var sim6Id = Guid.Parse("21000000-0000-0000-0000-000000000007"); // 0986868686

            var sellerPhuQuy = Guid.Parse("11000000-0000-0000-0000-000000000003");
            var sellerDaiPhat = Guid.Parse("11000000-0000-0000-0000-000000000004");

            var valuations = new List<SimValuation>
            {
                new()
                {
                    Id = Guid.Parse("e1000000-0000-0000-0000-000000000001"),
                    SimNumberId = sim1Id,
                    UserAccountId = sellerPhuQuy,
                    BaselinePrice = 1500000000m,
                    MarketMultiplier = 1.20f,
                    SuggestedPrice = 1800000000m,
                    MinPrice = 1500000000m,
                    MaxPrice = 2200000000m,
                    ConfidenceScore = 0.98f,
                    AiModelName = "gemini-3-flash-preview",
                    ValuationReasoning = "SIM 0988888888 là siêu phẩm Bát Quý 8 thuộc đầu số cổ 098 của Viettel Telecom. Số 8 tượng trưng cho Bát Bạch Phát Tài, mang lại quyền uy và vượng khí tột bậc cho chủ nhân.",
                    FengShuiAnalysis = "Quẻ đại cát, thuộc hành Thổ tương sinh với mệnh Kim và Thổ. Dãy số thuần dương 8 số 8 tạo dòng chảy tài lộc vô tận.",
                    AppliedToSim = true
                },
                new()
                {
                    Id = Guid.Parse("e1000000-0000-0000-0000-000000000002"),
                    SimNumberId = sim2Id,
                    UserAccountId = sellerPhuQuy,
                    BaselinePrice = 480000000m,
                    MarketMultiplier = 1.15f,
                    SuggestedPrice = 550000000m,
                    MinPrice = 480000000m,
                    MaxPrice = 650000000m,
                    ConfidenceScore = 0.95f,
                    AiModelName = "gemini-3-flash-preview",
                    ValuationReasoning = "SIM 0909999999 là dòng SIM Lục quý 9 đầu gánh 0909 của MobiFone. Số 9 tượng trưng cho Cửu Ngũ Chí Tôn, sự trường thọ và vĩnh cửu.",
                    FengShuiAnalysis = "Hành Hỏa vượng, tương sinh xuất sắc với người mang mệnh Thổ và mệnh Hỏa.",
                    AppliedToSim = true
                },
                new()
                {
                    Id = Guid.Parse("e1000000-0000-0000-0000-000000000003"),
                    SimNumberId = sim3Id,
                    UserAccountId = sellerDaiPhat,
                    BaselinePrice = 85000000m,
                    MarketMultiplier = 1.25f,
                    SuggestedPrice = 105000000m,
                    MinPrice = 85000000m,
                    MaxPrice = 130000000m,
                    ConfidenceScore = 0.92f,
                    AiModelName = "gemini-3-flash-preview",
                    ValuationReasoning = "SIM 0912345678 sở hữu chuỗi Sảnh Tiến Rồng 8 số liên tiếp (12345678) kết hợp đầu số cổ 091 của VinaPhone, biểu tượng cho sự nghiệp thăng quan tiến chức.",
                    FengShuiAnalysis = "Dãy số tiến liên hoàn mang trường năng lượng phát triển mạnh mẽ và liên tục cho gia chủ kinh doanh.",
                    AppliedToSim = true
                },
                new()
                {
                    Id = Guid.Parse("e1000000-0000-0000-0000-000000000004"),
                    SimNumberId = sim4Id,
                    UserAccountId = sellerDaiPhat,
                    BaselinePrice = 65000000m,
                    MarketMultiplier = 1.10f,
                    SuggestedPrice = 72000000m,
                    MinPrice = 60000000m,
                    MaxPrice = 85000000m,
                    ConfidenceScore = 0.90f,
                    AiModelName = "gemini-3-flash-preview",
                    ValuationReasoning = "SIM 0888686868 mang đầu số Vina Song Phát 0888 kết hợp đuôi Taxi Lộc Phát kép 686868, dòng số hotline đỉnh cao cho doanh nghiệp thương mại.",
                    FengShuiAnalysis = "Sự phối hợp giữa các chữ số 6 (Lộc) và 8 (Phát) tạo nên thế trận chiêu tài hút lộc không ngừng.",
                    AppliedToSim = false
                },
                new()
                {
                    Id = Guid.Parse("e1000000-0000-0000-0000-000000000005"),
                    SimNumberId = sim5Id,
                    UserAccountId = sellerPhuQuy,
                    BaselinePrice = 32000000m,
                    MarketMultiplier = 1.10f,
                    SuggestedPrice = 35000000m,
                    MinPrice = 30000000m,
                    MaxPrice = 42000000m,
                    ConfidenceScore = 0.88f,
                    AiModelName = "gemini-3-flash-preview",
                    ValuationReasoning = "SIM 0797979799 thuộc dòng Taxi Thần Tài Lớn 7979799 của MobiFone, mang ý nghĩa Thần tài luôn đồng hành và bảo hộ trong mọi dự án đầu tư.",
                    FengShuiAnalysis = "Số 7 và 9 mang năng lượng Thần tài phù trợ thịnh vượng, hanh thông trong giao dịch mua bán.",
                    AppliedToSim = false
                },
                new()
                {
                    Id = Guid.Parse("e1000000-0000-0000-0000-000000000006"),
                    SimNumberId = sim6Id,
                    UserAccountId = sellerPhuQuy,
                    BaselinePrice = 1850000000m,
                    MarketMultiplier = 1.189f,
                    SuggestedPrice = 2200000000m,
                    MinPrice = 1900000000m,
                    MaxPrice = 2500000000m,
                    ConfidenceScore = 0.99f,
                    AiModelName = "gemini-3-flash-preview",
                    ValuationReasoning = "SIM 0986868686 đạt đẳng cấp Siêu VIP Đại Taxi 4 cặp Lộc Phát 86 liên tiếp, thuộc đầu số cổ 098 Viettel Telecom. Khi áp dụng nhịp tối ưu 2.2.2.2.2 (09.86.86.86.86), số điện thoại bộc lộ trọn vẹn 4 thế Phát Lộc kép, hoàn toàn sạch số 4 và 7 (Không Thất Bát). So với nhịp mặc định 3.3.4 (098.686.8686 làm đứt đoạn cặp 86), nhịp 2.2.2.2.2 giúp nâng tầm giá trị SIM vượt trội lên mức 2.2 tỷ VND.",
                    FengShuiAnalysis = "Sự lặp lại hoàn hảo của 4 cặp số 86 (Bát Lộc) trên nền đầu số cổ 098 tạo nên thế phong thủy Đắc Lộc Sinh Tiền vĩnh cửu. Dãy số tương sinh vượng khí tối đa cho gia chủ kinh doanh.",
                    AppliedToSim = true
                }
            };

            await context.SimValuations.AddRangeAsync(valuations);
            await context.SaveChangesAsync();
        }
    }

    // ─────────────────────────────────────────────────────────────
    //  6. Level 4 & 5: Các phiên đấu giá, Bids & Gian lận
    // ─────────────────────────────────────────────────────────────
    private static async Task SeedAuctionsAndBidsAsync(TrustSimDbContext context)
    {
        var sellerPhuQuy = Guid.Parse("11000000-0000-0000-0000-000000000003");
        var sellerDaiPhat = Guid.Parse("11000000-0000-0000-0000-000000000004");
        var bidderDaiGia = Guid.Parse("11000000-0000-0000-0000-000000000005");
        var bidderKinhDoanh = Guid.Parse("11000000-0000-0000-0000-000000000006");

        var sim01 = Guid.Parse("21000000-0000-0000-0000-000000000001"); // 0988888888 (auc1 - English Schedule)
        var sim03 = Guid.Parse("21000000-0000-0000-0000-000000000003"); // 0912345678 (auc2 - Dutch Schedule)
        var sim07 = Guid.Parse("21000000-0000-0000-0000-000000000007"); // 0986868686 (auc3 - English Active)
        var sim04 = Guid.Parse("21000000-0000-0000-0000-000000000004"); // 0888686868 (auc4 - Dutch Active)
        var sim02 = Guid.Parse("21000000-0000-0000-0000-000000000002"); // 0909999999 (auc5 - English End)

        // 1. AUC1: English - SCHEDULE (Chưa bắt đầu, mở đăng ký đặt cọc)
        var auc1 = await context.Auctions.FirstOrDefaultAsync(a => a.Id == Guid.Parse("31000000-0000-0000-0000-000000000001"));
        if (auc1 == null)
        {
            auc1 = new Auction
            {
                Id = Guid.Parse("31000000-0000-0000-0000-000000000001"),
                AuctionCode = "AUC-20260901-001",
                AuctionType = AuctionType.ENGLISH,
                AuctionStatus = AuctionStatus.SCHEDULE,
                StartingPrice = 500000000m,
                CurrentPrice = 500000000m,
                ReservePrice = 600000000m,
                StartAt = DateTime.UtcNow.AddMinutes(15),
                EndAt = DateTime.UtcNow.AddHours(4),
                RegistrationStartAt = DateTime.UtcNow.AddDays(-1),
                RegistrationEndAt = DateTime.UtcNow.AddMinutes(15),
                LockVersion = 1,
                AuthorId = sellerPhuQuy,
                SimNumberId = sim01
            };
            await context.Auctions.AddAsync(auc1);
        }
        else
        {
            auc1.AuctionStatus = AuctionStatus.SCHEDULE;
            auc1.StartingPrice = 500000000m;
            auc1.CurrentPrice = 500000000m;
            auc1.StartAt = DateTime.UtcNow.AddMinutes(15);
            auc1.EndAt = DateTime.UtcNow.AddHours(4);
            auc1.RegistrationStartAt = DateTime.UtcNow.AddDays(-1);
            auc1.RegistrationEndAt = DateTime.UtcNow.AddMinutes(15);
        }

        // 2. AUC2: Dutch - SCHEDULE (Chưa bắt đầu, mở đăng ký đặt cọc)
        var auc2 = await context.Auctions.FirstOrDefaultAsync(a => a.Id == Guid.Parse("31000000-0000-0000-0000-000000000002"));
        if (auc2 == null)
        {
            auc2 = new Auction
            {
                Id = Guid.Parse("31000000-0000-0000-0000-000000000002"),
                AuctionCode = "AUC-20260905-002",
                AuctionType = AuctionType.DUTCH,
                AuctionStatus = AuctionStatus.SCHEDULE,
                StartingPrice = 100000000m,
                CurrentPrice = 100000000m,
                ReservePrice = 50000000m,
                StartAt = DateTime.UtcNow.AddMinutes(10),
                EndAt = DateTime.UtcNow.AddHours(2),
                RegistrationStartAt = DateTime.UtcNow.AddDays(-1),
                RegistrationEndAt = DateTime.UtcNow.AddMinutes(10),
                LockVersion = 1,
                AuthorId = sellerDaiPhat,
                SimNumberId = sim03
            };
            await context.Auctions.AddAsync(auc2);
        }
        else
        {
            auc2.AuctionStatus = AuctionStatus.SCHEDULE;
            auc2.StartingPrice = 100000000m;
            auc2.CurrentPrice = 100000000m;
            auc2.StartAt = DateTime.UtcNow.AddMinutes(10);
            auc2.EndAt = DateTime.UtcNow.AddHours(2);
            auc2.RegistrationStartAt = DateTime.UtcNow.AddDays(-1);
            auc2.RegistrationEndAt = DateTime.UtcNow.AddMinutes(10);
        }

        // 3. AUC3: English - SCHEDULE (Phiên đấu giá kiểu Anh, mở đăng ký đặt cọc)
        var auc3 = await context.Auctions.FirstOrDefaultAsync(a => a.Id == Guid.Parse("31000000-0000-0000-0000-000000000003"));
        if (auc3 == null)
        {
            auc3 = new Auction
            {
                Id = Guid.Parse("31000000-0000-0000-0000-000000000003"),
                AuctionCode = "AUC-20260901-003",
                AuctionType = AuctionType.ENGLISH,
                AuctionStatus = AuctionStatus.SCHEDULE,
                StartingPrice = 1500000000m,
                CurrentPrice = 1500000000m,
                ReservePrice = 1800000000m,
                StartAt = DateTime.UtcNow.AddMinutes(20),
                EndAt = DateTime.UtcNow.AddHours(3),
                RegistrationStartAt = DateTime.UtcNow.AddDays(-2),
                RegistrationEndAt = DateTime.UtcNow.AddMinutes(20),
                LockVersion = 1,
                AuthorId = sellerPhuQuy,
                SimNumberId = sim07
            };
            await context.Auctions.AddAsync(auc3);
        }
        else
        {
            auc3.AuctionCode = "AUC-20260901-003";
            auc3.AuctionType = AuctionType.ENGLISH;
            auc3.AuctionStatus = AuctionStatus.SCHEDULE;
            auc3.StartingPrice = 1500000000m;
            auc3.CurrentPrice = 1500000000m;
            auc3.StartAt = DateTime.UtcNow.AddMinutes(20);
            auc3.EndAt = DateTime.UtcNow.AddHours(3);
            auc3.RegistrationStartAt = DateTime.UtcNow.AddDays(-2);
            auc3.RegistrationEndAt = DateTime.UtcNow.AddMinutes(20);
            auc3.SimNumberId = sim07;
        }

        // 4. AUC4: Dutch - SCHEDULE (Phiên đấu giá giảm giá kiểu Hà Lan, mở đăng ký đặt cọc)
        var auc4 = await context.Auctions.FirstOrDefaultAsync(a => a.Id == Guid.Parse("31000000-0000-0000-0000-000000000004"));
        if (auc4 == null)
        {
            auc4 = new Auction
            {
                Id = Guid.Parse("31000000-0000-0000-0000-000000000004"),
                AuctionCode = "AUC-20260905-004",
                AuctionType = AuctionType.DUTCH,
                AuctionStatus = AuctionStatus.SCHEDULE,
                StartingPrice = 80000000m,
                CurrentPrice = 80000000m,
                ReservePrice = 40000000m,
                StartAt = DateTime.UtcNow.AddMinutes(25),
                EndAt = DateTime.UtcNow.AddHours(2),
                RegistrationStartAt = DateTime.UtcNow.AddDays(-2),
                RegistrationEndAt = DateTime.UtcNow.AddMinutes(25),
                LockVersion = 1,
                AuthorId = sellerDaiPhat,
                SimNumberId = sim04
            };
            await context.Auctions.AddAsync(auc4);
        }
        else
        {
            auc4.AuctionStatus = AuctionStatus.SCHEDULE;
            auc4.StartingPrice = 80000000m;
            auc4.CurrentPrice = 80000000m;
            auc4.StartAt = DateTime.UtcNow.AddMinutes(25);
            auc4.EndAt = DateTime.UtcNow.AddHours(2);
            auc4.RegistrationStartAt = DateTime.UtcNow.AddDays(-2);
            auc4.RegistrationEndAt = DateTime.UtcNow.AddMinutes(25);
            auc4.SimNumberId = sim04;
        }

        // 5. AUC5: English - END (Phiên đã xong trong quá khứ liên kết TradeTransaction)
        var auc5 = await context.Auctions.FirstOrDefaultAsync(a => a.Id == Guid.Parse("31000000-0000-0000-0000-000000000005"));
        if (auc5 == null)
        {
            auc5 = new Auction
            {
                Id = Guid.Parse("31000000-0000-0000-0000-000000000005"),
                AuctionCode = "AUC-20260828-005",
                AuctionType = AuctionType.ENGLISH,
                AuctionStatus = AuctionStatus.END,
                StartingPrice = 150000000m,
                CurrentPrice = 210000000m,
                ReservePrice = 180000000m,
                StartAt = DateTime.UtcNow.AddDays(-5),
                EndAt = DateTime.UtcNow.AddDays(-2),
                RegistrationStartAt = DateTime.UtcNow.AddDays(-8),
                RegistrationEndAt = DateTime.UtcNow.AddDays(-5),
                LockVersion = 5,
                AuthorId = sellerPhuQuy,
                SimNumberId = sim02
            };
            await context.Auctions.AddAsync(auc5);
        }

        // 6. AUC6: English - END (Phiên vừa kết thúc thành công, quỹ Escrow đã nạp, đang Chờ Ký Hợp Đồng)
        var sim06 = Guid.Parse("21000000-0000-0000-0000-000000000006"); // 0966668888
        var auc6 = await context.Auctions.FirstOrDefaultAsync(a => a.Id == Guid.Parse("31000000-0000-0000-0000-000000000006"));
        if (auc6 == null)
        {
            auc6 = new Auction
            {
                Id = Guid.Parse("31000000-0000-0000-0000-000000000006"),
                AuctionCode = "AUC-20261010-006",
                AuctionType = AuctionType.ENGLISH,
                AuctionStatus = AuctionStatus.END,
                StartingPrice = 100000000m,
                CurrentPrice = 120000000m,
                ReservePrice = 100000000m,
                StartAt = DateTime.UtcNow.AddHours(-3),
                EndAt = DateTime.UtcNow.AddMinutes(-30),
                RegistrationStartAt = DateTime.UtcNow.AddDays(-1),
                RegistrationEndAt = DateTime.UtcNow.AddHours(-3),
                LockVersion = 3,
                AuthorId = sellerPhuQuy,
                SimNumberId = sim06
            };
            await context.Auctions.AddAsync(auc6);
        }

        // 7. AUC7: English - END (Phiên đấu giá đã xong và thanh lý thành công 100% liên kết trade3)
        var sim05 = Guid.Parse("21000000-0000-0000-0000-000000000005"); // 0797979799
        var auc7 = await context.Auctions.FirstOrDefaultAsync(a => a.Id == Guid.Parse("31000000-0000-0000-0000-000000000007"));
        if (auc7 == null)
        {
            auc7 = new Auction
            {
                Id = Guid.Parse("31000000-0000-0000-0000-000000000007"),
                AuctionCode = "AUC-20260815-007",
                AuctionType = AuctionType.ENGLISH,
                AuctionStatus = AuctionStatus.END,
                StartingPrice = 25000000m,
                CurrentPrice = 35000000m,
                ReservePrice = 30000000m,
                StartAt = DateTime.UtcNow.AddDays(-15),
                EndAt = DateTime.UtcNow.AddDays(-12),
                RegistrationStartAt = DateTime.UtcNow.AddDays(-20),
                RegistrationEndAt = DateTime.UtcNow.AddDays(-15),
                LockVersion = 3,
                AuthorId = sellerPhuQuy,
                SimNumberId = sim05
            };
            await context.Auctions.AddAsync(auc7);
        }

        await context.SaveChangesAsync();

        // 2. Auction Rules (32000000-...)
        var rule1 = await context.AuctionRules.FirstOrDefaultAsync(r => r.AuctionId == auc1.Id);
        if (rule1 == null)
        {
            rule1 = new AuctionRule
            {
                Id = Guid.Parse("32000000-0000-0000-0000-000000000001"),
                AuctionId = auc1.Id,
                MinimumBidIncrement = 10000000m,
                DepositAmount = 50000000m,
                SellerDepositAmount = 25000000m,
                SellerDepositRate = 0.05m,
                SigningGracePeriodHours = 24,
                SigningGracePeriodMinutes = 1440,
                MaxStepMultiplier = 10,
                MaxSnipeExtensionsPerParticipant = 3,
                PaymentGracePeriodHours = 24,
                MaximumBidCountPerParticipant = 50,
                MaximumBidCountPerMinute = 10,
                MinimumBidIntervalSeconds = 1.0f,
                ExtensionThresholdSeconds = 120.0f,
                ExtensionDurationSeconds = 300.0f,
                MaximumExtensionCount = 5
            };
            await context.AuctionRules.AddAsync(rule1);
        }

        var rule2 = await context.AuctionRules.FirstOrDefaultAsync(r => r.AuctionId == auc2.Id);
        if (rule2 == null)
        {
            rule2 = new AuctionRule
            {
                Id = Guid.Parse("32000000-0000-0000-0000-000000000002"),
                AuctionId = auc2.Id,
                MinimumBidIncrement = 0m,
                DepositAmount = 10000000m,
                SellerDepositAmount = 5000000m,
                SellerDepositRate = 0.05m,
                SigningGracePeriodHours = 24,
                SigningGracePeriodMinutes = 1440,
                PaymentGracePeriodHours = 24,
                MaximumBidCountPerParticipant = 1,
                MaximumBidCountPerMinute = 1,
                MinimumBidIntervalSeconds = 0.0f,
                DutchDecreaseAmount = 2000000m,
                DutchDecreaseIntervalSeconds = 60.0f
            };
            await context.AuctionRules.AddAsync(rule2);
        }

        var rule3 = await context.AuctionRules.FirstOrDefaultAsync(r => r.AuctionId == auc3.Id);
        if (rule3 == null)
        {
            rule3 = new AuctionRule
            {
                Id = Guid.Parse("32000000-0000-0000-0000-000000000003"),
                AuctionId = auc3.Id,
                MinimumBidIncrement = 50000000m,
                DepositAmount = 150000000m,
                SellerDepositAmount = 75000000m,
                SellerDepositRate = 0.05m,
                SigningGracePeriodHours = 24,
                SigningGracePeriodMinutes = 1440,
                MaxStepMultiplier = 10,
                MaxSnipeExtensionsPerParticipant = 3,
                PaymentGracePeriodHours = 24,
                MaximumBidCountPerParticipant = 50,
                MaximumBidCountPerMinute = 10,
                MinimumBidIntervalSeconds = 1.0f,
                ExtensionThresholdSeconds = 120.0f,
                ExtensionDurationSeconds = 300.0f,
                MaximumExtensionCount = 5
            };
            await context.AuctionRules.AddAsync(rule3);
        }

        var rule4 = await context.AuctionRules.FirstOrDefaultAsync(r => r.AuctionId == auc4.Id);
        if (rule4 == null)
        {
            rule4 = new AuctionRule
            {
                Id = Guid.Parse("32000000-0000-0000-0000-000000000004"),
                AuctionId = auc4.Id,
                MinimumBidIncrement = 0m,
                DepositAmount = 8000000m,
                SellerDepositAmount = 4000000m,
                SellerDepositRate = 0.05m,
                SigningGracePeriodHours = 24,
                SigningGracePeriodMinutes = 1440,
                PaymentGracePeriodHours = 24,
                MaximumBidCountPerParticipant = 1,
                MaximumBidCountPerMinute = 1,
                MinimumBidIntervalSeconds = 0.0f,
                DutchDecreaseAmount = 2000000m,
                DutchDecreaseIntervalSeconds = 60.0f
            };
            await context.AuctionRules.AddAsync(rule4);
        }

        var rule6 = await context.AuctionRules.FirstOrDefaultAsync(r => r.AuctionId == auc6.Id);
        if (rule6 == null)
        {
            rule6 = new AuctionRule
            {
                Id = Guid.Parse("32000000-0000-0000-0000-000000000006"),
                AuctionId = auc6.Id,
                MinimumBidIncrement = 10000000m,
                DepositAmount = 10000000m,
                SellerDepositAmount = 5000000m,
                SellerDepositRate = 0.05m,
                SigningGracePeriodHours = 24,
                SigningGracePeriodMinutes = 1440,
                MaxStepMultiplier = 10,
                MaxSnipeExtensionsPerParticipant = 3,
                PaymentGracePeriodHours = 24,
                MaximumBidCountPerParticipant = 50,
                MaximumBidCountPerMinute = 10,
                MinimumBidIntervalSeconds = 1.0f
            };
            await context.AuctionRules.AddAsync(rule6);
        }

        // Dọn sạch toàn bộ participants, bids, deposits, results cũ khỏi tất cả các phiên test (auc1, auc2, auc3, auc4)
        // để tester tự do thực hiện luồng đặt cọc & trả giá từ đầu bằng bất kỳ tài khoản nào
        var testAucIds = new[] { auc1.Id, auc2.Id, auc3.Id, auc4.Id };
        var staleBids = await context.Bids.Where(b => testAucIds.Contains(b.AuctionId)).ToListAsync();
        if (staleBids.Count > 0) context.Bids.RemoveRange(staleBids);

        var staleDeposits = await context.AuctionDeposits.Where(d => d.AuctionParticipant != null && testAucIds.Contains(d.AuctionParticipant.AuctionId)).ToListAsync();
        if (staleDeposits.Count > 0) context.AuctionDeposits.RemoveRange(staleDeposits);

        var staleParticipants = await context.AuctionParticipants.Where(p => testAucIds.Contains(p.AuctionId)).ToListAsync();
        if (staleParticipants.Count > 0) context.AuctionParticipants.RemoveRange(staleParticipants);

        var staleResults = await context.AuctionResults.Where(r => testAucIds.Contains(r.AuctionId)).ToListAsync();
        if (staleResults.Count > 0) context.AuctionResults.RemoveRange(staleResults);

        await context.SaveChangesAsync();
    }

    // ─────────────────────────────────────────────────────────────
    //  7. Level 4 -> 6: Giao dịch chuyển nhượng, Hợp đồng & Ký quỹ
    // ─────────────────────────────────────────────────────────────
    private static async Task SeedTradeAndContractsAsync(TrustSimDbContext context)
    {
        if (await context.TradeTransactions.AnyAsync()) return;

        var auc5Id = Guid.Parse("31000000-0000-0000-0000-000000000005");
        var auc6Id = Guid.Parse("31000000-0000-0000-0000-000000000006");
        var auc7Id = Guid.Parse("31000000-0000-0000-0000-000000000007");
        var sellerPhuQuy = Guid.Parse("11000000-0000-0000-0000-000000000003");
        var bidderDaiGia = Guid.Parse("11000000-0000-0000-0000-000000000005");
        var bidderKinhDoanh = Guid.Parse("11000000-0000-0000-0000-000000000006");
        var sim02 = Guid.Parse("21000000-0000-0000-0000-000000000002"); // 0909999999
        var sim05 = Guid.Parse("21000000-0000-0000-0000-000000000005"); // 0797979799
        var sim06 = Guid.Parse("21000000-0000-0000-0000-000000000006"); // 0966668888

        // ══════════════════════════════════════════════════════════════
        // GIAO DỊCH 1: TRD-20260830-001 (ĐÃ KÝ XONG - FULLY_SIGNED)
        // Dùng test Tab 2 (Xem/Tải PDF) và Tab 3 (Kiểm định SHA-256 PAdES)
        // ══════════════════════════════════════════════════════════════
        var trade1 = new TradeTransaction
        {
            Id = Guid.Parse("41000000-0000-0000-0000-000000000001"),
            TradeTransactionCode = "TRD-20260830-001",
            TradeTransactionStatus = TradeTransactionStatus.PendingTransfer,
            EscrowDeadline = DateTime.UtcNow.AddDays(1),
            SigningDeadline = DateTime.UtcNow.AddDays(2),
            TransferDeadline = DateTime.UtcNow.AddDays(5),
            LiquidationDeadline = DateTime.UtcNow.AddDays(3),
            CompletedAt = DateTime.UtcNow,
            AuctionId = auc5Id,
            BuyerId = bidderKinhDoanh,
            SellerId = sellerPhuQuy,
            SimNumberId = sim02
        };
        await context.TradeTransactions.AddAsync(trade1);

        var escrow1 = new Escrow
        {
            Id = Guid.Parse("42000000-0000-0000-0000-000000000001"),
            EscrowAmount = 210000000m,
            EscrowStatus = EscrowStatus.HELD,
            HeldAt = DateTime.UtcNow.AddDays(-2),
            AuctionDepositId = null,
            TradeTransactionId = trade1.Id
        };
        await context.Escrows.AddAsync(escrow1);

        var contract1 = new TransferContract
        {
            Id = Guid.Parse("43000000-0000-0000-0000-000000000001"),
            WinningNoticeUrl = "https://storage.trustsim.vn/contracts/PhieuChotGia_TRD-20260830-001_0909999999.pdf",
            WinningNoticeHash = "a1b2c3d4e5f60718293a4b5c6d7e8f90123456789abcdef0123456789abcdef0",
            DocumentUrl = "https://storage.trustsim.vn/contracts/TRD-20260830-001.pdf",
            DocumentHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            LiquidationDocumentUrl = "https://storage.trustsim.vn/contracts/BienBanThanhLy_TRD-20260830-001_0909999999_Signed.pdf",
            LiquidationDocumentHash = "f0e1d2c3b4a5968778695a4b3c2d1e0f0123456789abcdef0123456789abcdef",
            LiquidationSealedAt = DateTime.UtcNow.AddHours(-2),
            BlockchainTxHash = "0x7f9fad1c0e5a83b275c4e976ec4e0626a23531b79f83526d11f71a938c0f5f84",
            ContractStatus = ContractStatus.FULLY_SIGNED,
            PadesSignatureSerial = "4A8F9C1288B1",
            PadesSignatureHash = "7f9fad1c0e5a83b275c4e976ec4e0626a23531b79f83526d11f71a938c0f5f84",
            TsaTimestamp = DateTime.UtcNow.AddDays(-1),
            TsaAuthority = "freetsa.org",
            SealedAt = DateTime.UtcNow.AddDays(-1),
            IsAutoEnforced = false,
            TradeTransactionId = trade1.Id
        };
        await context.TransferContracts.AddAsync(contract1);

        var sigSeller = new DigitalSignature
        {
            Id = Guid.Parse("44000000-0000-0000-0000-000000000001"),
            SignatureRole = SignatureRole.SELLER,
            AuthMethod = "EMAIL_OTP",
            IpAddress = "127.0.0.1",
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0 TrustSim-Seeder",
            OtpCodeHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            OtpVerifiedAt = DateTime.UtcNow.AddDays(-1),
            SignedAt = DateTime.UtcNow.AddDays(-1),
            AuditMetadataJson = "{\"role\":\"SELLER\",\"method\":\"EMAIL_OTP\",\"consent\":true}",
            PublicKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA3003...",
            CryptographicSignature = "KycSig_Seller_PhuQuy_RSA_Signature_Hash_Value_001...",
            TransferContractId = contract1.Id,
            UserId = sellerPhuQuy
        };

        var sigBuyer = new DigitalSignature
        {
            Id = Guid.Parse("44000000-0000-0000-0000-000000000002"),
            SignatureRole = SignatureRole.BUYER,
            AuthMethod = "EMAIL_OTP",
            IpAddress = "127.0.0.1",
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0 TrustSim-Seeder",
            OtpCodeHash = "6b86b273ff34fce19d6b804eff5a3f5747ada4eaa22f1d49c01e52ddb7875b4b",
            OtpVerifiedAt = DateTime.UtcNow.AddHours(-22),
            SignedAt = DateTime.UtcNow.AddHours(-22),
            AuditMetadataJson = "{\"role\":\"BUYER\",\"method\":\"EMAIL_OTP\",\"consent\":true}",
            PublicKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA6006...",
            CryptographicSignature = "KycSig_Buyer_MinhTri_RSA_Signature_Hash_Value_002...",
            TransferContractId = contract1.Id,
            UserId = bidderKinhDoanh
        };
        await context.DigitalSignatures.AddRangeAsync(sigSeller, sigBuyer);

        var transfer = new SimTransfer
        {
            Id = Guid.Parse("45000000-0000-0000-0000-000000000001"),
            StartAt = DateTime.UtcNow.AddDays(-1),
            Deadline = DateTime.UtcNow.AddDays(3),
            SimTransferStatus = SimTransferStatus.SELLER_PROOF_SUBMITTED,
            TradeTransactionId = trade1.Id
        };
        await context.SimTransfers.AddAsync(transfer);

        var proof = new TransferProof
        {
            Id = Guid.Parse("46000000-0000-0000-0000-000000000001"),
            AuctionId = auc5Id,
            SimTransferId = transfer.Id,
            SubmittedByUserId = sellerPhuQuy,
            Description = "Phiếu tiếp nhận sang tên chính chủ tại cửa hàng MobiFone 84 Bà Triệu",
            ProofType = TransferProofType.SELLER_HANDOVER,
            ProofStatus = ProofStatus.PENDING,
            VerifiedAt = null
        };
        await context.TransferProofs.AddAsync(proof);

        var proofImage = new TransferProofImage
        {
            Id = Guid.Parse("47000000-0000-0000-0000-000000000001"),
            TransferProofId = proof.Id,
            ImageUrl = "https://storage.trustsim.vn/proofs/mobifone_transfer_0909999999.jpg",
            FileName = "mobifone_transfer_0909999999.jpg",
            ContentType = "image/jpeg",
            SortOrder = 0
        };
        await context.TransferProofImages.AddAsync(proofImage);

        // ══════════════════════════════════════════════════════════════
        // GIAO DỊCH 2: TRD-20261010-002 (CHỜ KÝ SỐ - PendingSignature)
        // Dùng test Tab 1 (Xem Preview HTML) và Bàn điều khiển Ký OTP
        // ══════════════════════════════════════════════════════════════
        var trade2 = new TradeTransaction
        {
            Id = Guid.Parse("41000000-0000-0000-0000-000000000002"),
            TradeTransactionCode = "TRD-20261010-002",
            TradeTransactionStatus = TradeTransactionStatus.PendingSignature,
            EscrowDeadline = DateTime.UtcNow.AddDays(1),
            SigningDeadline = DateTime.UtcNow.AddHours(24),
            TransferDeadline = DateTime.UtcNow.AddDays(4),
            LiquidationDeadline = DateTime.UtcNow.AddDays(7),
            CompletedAt = DateTime.UtcNow,
            AuctionId = auc6Id,
            BuyerId = bidderDaiGia,
            SellerId = sellerPhuQuy,
            SimNumberId = sim06
        };
        await context.TradeTransactions.AddAsync(trade2);

        var escrow2 = new Escrow
        {
            Id = Guid.Parse("42000000-0000-0000-0000-000000000002"),
            EscrowAmount = 120000000m,
            EscrowStatus = EscrowStatus.HELD,
            HeldAt = DateTime.UtcNow.AddMinutes(-10),
            AuctionDepositId = null,
            TradeTransactionId = trade2.Id
        };
        await context.Escrows.AddAsync(escrow2);

        var contract2 = new TransferContract
        {
            Id = Guid.Parse("43000000-0000-0000-0000-000000000002"),
            WinningNoticeUrl = "https://storage.trustsim.vn/contracts/PhieuChotGia_TRD-20261010-002_0966668888.pdf",
            WinningNoticeHash = "c3d4e5f60718293a4b5c6d7e8f90123456789abcdef0123456789abcdef0a1b2",
            DocumentUrl = string.Empty,
            DocumentHash = string.Empty,
            BlockchainTxHash = string.Empty,
            ContractStatus = ContractStatus.DRAFT,
            TradeTransactionId = trade2.Id
        };
        await context.TransferContracts.AddAsync(contract2);

        // ══════════════════════════════════════════════════════════════
        // GIAO DỊCH 3: TRD-20260820-003 (ĐÃ HOÀN TẤT THANH LÝ 100% - Completed)
        // Dùng test xem trước và tải cả 3 văn bản điện tử hoàn tất từ A-Z
        // ══════════════════════════════════════════════════════════════
        var trade3 = new TradeTransaction
        {
            Id = Guid.Parse("41000000-0000-0000-0000-000000000003"),
            TradeTransactionCode = "TRD-20260820-003",
            TradeTransactionStatus = TradeTransactionStatus.Completed,
            EscrowDeadline = DateTime.UtcNow.AddDays(-10),
            SigningDeadline = DateTime.UtcNow.AddDays(-8),
            TransferDeadline = DateTime.UtcNow.AddDays(-3),
            LiquidationDeadline = DateTime.UtcNow.AddDays(-1),
            CompletedAt = DateTime.UtcNow.AddDays(-1),
            AuctionId = auc7Id,
            BuyerId = bidderDaiGia,
            SellerId = sellerPhuQuy,
            SimNumberId = sim05
        };
        await context.TradeTransactions.AddAsync(trade3);

        var escrow3 = new Escrow
        {
            Id = Guid.Parse("42000000-0000-0000-0000-000000000003"),
            EscrowAmount = 35000000m,
            EscrowStatus = EscrowStatus.RELEASED,
            HeldAt = DateTime.UtcNow.AddDays(-10),
            AuctionDepositId = null,
            TradeTransactionId = trade3.Id
        };
        await context.Escrows.AddAsync(escrow3);

        var contract3 = new TransferContract
        {
            Id = Guid.Parse("43000000-0000-0000-0000-000000000003"),
            WinningNoticeUrl = "https://storage.trustsim.vn/contracts/PhieuChotGia_TRD-20260820-003_0797979799.pdf",
            WinningNoticeHash = "789abcdef0123456789abcdef0a1b2c3d4e5f60718293a4b5c6d7e8f90123456",
            DocumentUrl = "https://storage.trustsim.vn/contracts/TRD-20260820-003.pdf",
            DocumentHash = "7f9fad1c0e5a83b275c4e976ec4e0626a23531b79f83526d11f71a938c0f5f84",
            LiquidationDocumentUrl = "https://storage.trustsim.vn/contracts/BienBanThanhLy_TRD-20260820-003_0797979799_Signed.pdf",
            LiquidationDocumentHash = "a1b2c3d4e5f60718293a4b5c6d7e8f90123456789abcdef0123456789abcdef0",
            LiquidationSealedAt = DateTime.UtcNow.AddDays(-1),
            BlockchainTxHash = "0x8e1a7b4f3c2d1e0f0123456789abcdef0123456789abcdef0123456789abcdef",
            ContractStatus = ContractStatus.FULLY_SIGNED,
            PadesSignatureSerial = "5B9E0D2399C2",
            PadesSignatureHash = "8e1a7b4f3c2d1e0f0123456789abcdef0123456789abcdef0123456789abcdef",
            TsaTimestamp = DateTime.UtcNow.AddDays(-2),
            TsaAuthority = "freetsa.org",
            SealedAt = DateTime.UtcNow.AddDays(-2),
            IsAutoEnforced = false,
            TradeTransactionId = trade3.Id
        };
        await context.TransferContracts.AddAsync(contract3);

        var transfer3 = new SimTransfer
        {
            Id = Guid.Parse("45000000-0000-0000-0000-000000000003"),
            StartAt = DateTime.UtcNow.AddDays(-3),
            Deadline = DateTime.UtcNow.AddDays(-1),
            SimTransferStatus = SimTransferStatus.COMPLETED,
            TradeTransactionId = trade3.Id
        };
        await context.SimTransfers.AddAsync(transfer3);

        await context.SaveChangesAsync();
    }

    // ─────────────────────────────────────────────────────────────
    //  8. Level 6: Thông báo & Nhật ký kiểm toán hệ thống
    // ─────────────────────────────────────────────────────────────
    private static async Task SeedNotificationsAndAuditLogsAsync(TrustSimDbContext context)
    {
        if (await context.Notifications.AnyAsync()) return;

        var adminId = (await context.UserAccounts.FirstOrDefaultAsync(u => u.UserName == "admin"))?.Id 
            ?? await context.UserAccounts.Select(u => u.Id).FirstOrDefaultAsync();
        if (adminId == Guid.Empty) return;

        var bidderKinhDoanh = (await context.UserAccounts.FirstOrDefaultAsync(u => u.UserName == "bidder_kinh_doanh"))?.Id 
            ?? adminId;
        var userSpamBot = (await context.UserAccounts.FirstOrDefaultAsync(u => u.UserName == "user_suspicious_bot"))?.Id 
            ?? adminId;

        var notifs = new List<Notification>
        {
            new()
            {
                Id = Guid.Parse("51000000-0000-0000-0000-000000000001"),
                Title = "Chúc mừng bạn đã trúng đấu giá!",
                Content = "Bạn đã trúng phiên đấu giá SIM 0909999999 với giá 210,000,000đ. Vui lòng ký hợp đồng chuyển nhượng.",
                ActionUrl = "/trade/TRD-20260830-001",
                IsRead = false,
                UserId = bidderKinhDoanh
            },
            new()
            {
                Id = Guid.Parse("51000000-0000-0000-0000-000000000002"),
                Title = "Cảnh báo bảo mật tài khoản",
                Content = "Tài khoản của bạn tạm thời bị khóa tham gia đấu giá do nghi vấn hành vi tự động.",
                ActionUrl = "/security/appeals",
                IsRead = false,
                UserId = userSpamBot
            }
        };
        await context.Notifications.AddRangeAsync(notifs);

        var auditLogs = new List<AuditLog>
        {
            new()
            {
                Id = Guid.Parse("52000000-0000-0000-0000-000000000001"),
                AuditLogName = "Phê duyệt hồ sơ eKYC",
                ActionType = ActionType.UPDATE,
                NewData = "{\"status\":\"VERIFIED\"}",
                OldData = "{\"status\":\"PENDING\"}",
                IPAddress = "118.70.124.55",
                ActorId = adminId,
                EntityId = Guid.Parse("12000000-0000-0000-0000-000000000003"),
                EntityName = "UserProfile"
            },
            new()
            {
                Id = Guid.Parse("52000000-0000-0000-0000-000000000002"),
                AuditLogName = "Khóa người dùng gian lận đấu giá",
                ActionType = ActionType.UPDATE,
                NewData = "{\"status\":\"BANNED\"}",
                OldData = "{\"status\":\"DEPOSIT_PAID\"}",
                IPAddress = "14.225.211.89",
                ActorId = adminId,
                EntityId = Guid.Parse("33000000-0000-0000-0000-000000000003"),
                EntityName = "AuctionParticipant"
            }
        };
        await context.AuditLogs.AddRangeAsync(auditLogs);

        await context.SaveChangesAsync();
    }
}
