using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Application.Features.Financial.Validators;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Identity.Validators;
using TrustSimBackend.Application.Features.Trade.Helpers;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure;
using TrustSimBackend.Infrastructure.Services;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Configuration;

public class ConfigurationBindingAndValidationTests
{
    private static string ResolveApiDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "TrustSimBackend.sln")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull("workspace root containing TrustSimBackend.sln must exist");
        return Path.Combine(dir!.FullName, "TrustSimBackend.API");
    }

    private static IConfigurationRoot LoadJsonConfig(string fileName)
    {
        var apiDir = ResolveApiDirectory();
        var fullPath = Path.Combine(apiDir, fileName);
        File.Exists(fullPath).Should().BeTrue($"config file {fullPath} should exist");

        return new ConfigurationBuilder()
            .AddJsonFile(fullPath, optional: false, reloadOnChange: false)
            .Build();
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Example.json")]
    public void AppsettingsJsonWithSectionComments_ShouldParseBindAndPassValidateOnStart(string fileName)
    {
        var config = LoadJsonConfig(fileName);
        var services = new ServiceCollection();
        services.AddAppOptions(config);

        using var provider = services.BuildServiceProvider();

        // Trigger ValidateOnStart validators explicitly just as ASP.NET Core Host does
        var startupValidators = provider.GetServices<IStartupValidator>().ToList();
        startupValidators.Should().NotBeEmpty();
        foreach (var validator in startupValidators)
        {
            validator.Validate();
        }

        var jwt = provider.GetRequiredService<IOptions<JwtSettings>>().Value;
        jwt.SecretKey.Length.Should().BeGreaterThanOrEqualTo(32);
        jwt.AccessTokenExpiryMinutes.Should().Be(15);
        jwt.RefreshTokenExpiryDays.Should().Be(7);

        var security = provider.GetRequiredService<IOptions<SecurityPolicySettings>>().Value;
        security.PasswordRequiredLength.Should().Be(8);
        security.UserPinMaxFailedAttempts.Should().Be(5);
        security.UserPinLockMinutes.Should().Be(10);
        security.UserPinHashingIterations.Should().Be(100_000);
        security.HsmPublicKeyCacheMinutes.Should().Be(60);
        security.ContractOtpExpiryMinutes.Should().Be(5);
        security.PkiEncryptionSecret.Should().NotBeNullOrWhiteSpace();

        var platformFees = provider.GetRequiredService<IOptions<PlatformFeeSettings>>().Value;
        platformFees.DefaultFeePercent.Should().Be(0.05m);

        var walletLimits = provider.GetRequiredService<IOptions<WalletLimitSettings>>().Value;
        walletLimits.MinDepositAmount.Should().Be(10_000m);
        walletLimits.MaxDepositAmount.Should().Be(500_000_000m);
        walletLimits.MinWithdrawAmount.Should().Be(50_000m);
        walletLimits.MaxWithdrawAmount.Should().Be(100_000_000m);
        walletLimits.MaxAllowedFeeRatio.Should().Be(0.50m);

        var auctionDefaults = provider.GetRequiredService<IOptions<AuctionDefaultSettings>>().Value;
        auctionDefaults.SellerCompensationRate.Should().Be(0.50m);
        auctionDefaults.DefaultSellerDepositRate.Should().Be(0.05m);
        auctionDefaults.DefaultPaymentGracePeriodHours.Should().Be(24);
        auctionDefaults.MinimumUniqueBiddersForRunnerUp.Should().Be(2);
        auctionDefaults.MaxPriceGapRatioForRunnerUp.Should().Be(1.50m);

        var workerSchedules = provider.GetRequiredService<IOptions<WorkerScheduleSettings>>().Value;
        workerSchedules.LedgerAuditIntervalMinutes.Should().Be(10);
        workerSchedules.AuctionDbSyncIntervalSeconds.Should().Be(15);
        workerSchedules.TransferProofOutboxLeaseMinutes.Should().Be(2);

        var uploadLimits = provider.GetRequiredService<IOptions<UploadLimitSettings>>().Value;
        uploadLimits.EkycMaxFileBytes.Should().Be(5_242_880);
        uploadLimits.AvatarMaxFileBytes.Should().Be(5_242_880);
        uploadLimits.CatalogImportMaxFileBytes.Should().Be(20_971_520);
        uploadLimits.ChatAttachmentMaxFileBytes.Should().Be(26_214_400);

        var queryLimits = provider.GetRequiredService<IOptions<QueryLimitSettings>>().Value;
        queryLimits.DefaultPageSize.Should().Be(20);
        queryLimits.MaxPageSize.Should().Be(100);
        queryLimits.ManualChainVerifyMaxLimit.Should().Be(50_000);

        var gemini = provider.GetRequiredService<IOptions<GeminiSettings>>().Value;
        gemini.MarketSearchTimeoutSeconds.Should().Be(15);
        gemini.WebCrawlerTimeoutSeconds.Should().Be(45);
        gemini.EmbeddingTimeoutSeconds.Should().Be(30);
        gemini.MaxAgentToolTurns.Should().Be(3);

        var nvidia = provider.GetRequiredService<IOptions<NvidiaSettings>>().Value;
        nvidia.QuickCallTimeoutSeconds.Should().Be(18);
        nvidia.StreamCallTimeoutSeconds.Should().Be(25);

        var valuation = provider.GetRequiredService<IOptions<SimValuationOptions>>().Value;
        valuation.JobCacheTtlHours.Should().Be(2);
        valuation.JobInMemoryRetentionMinutes.Should().Be(30);
        valuation.JobExecutionTimeoutSeconds.Should().Be(120);
    }

    [Fact]
    public void ValidateOnStart_ShouldFailFast_WhenCriticalConfigBoundsAreInvalid()
    {
        var baseConfig = LoadJsonConfig("appsettings.Example.json");
        var overridden = new ConfigurationBuilder()
            .AddConfiguration(baseConfig)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PlatformFees:DefaultFeePercent"] = "0.75",
                ["WalletLimits:MinDepositAmount"] = "900000000",
                ["WalletLimits:MaxDepositAmount"] = "10000",
                ["JwtSettings:SecretKey"] = "too-short"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddAppOptions(overridden);
        using var provider = services.BuildServiceProvider();

        var failureMessages = new List<string>();
        foreach (var validator in provider.GetServices<IStartupValidator>())
        {
            try
            {
                validator.Validate();
            }
            catch (AggregateException agg)
            {
                failureMessages.AddRange(agg.Flatten().InnerExceptions
                    .OfType<OptionsValidationException>()
                    .SelectMany(e => e.Failures));
            }
            catch (OptionsValidationException ove)
            {
                failureMessages.AddRange(ove.Failures);
            }
        }

        failureMessages.Should().Contain(m => m.Contains("PlatformFees"));
        failureMessages.Should().Contain(m => m.Contains("WalletLimits"));
        failureMessages.Should().Contain(m => m.Contains("JwtSettings"));
    }

    [Fact]
    public void RefactoredComponents_ShouldHonorCustomInjectedOptions()
    {
        // 1. CreateWithdrawCommandValidator honors custom WalletLimitSettings
        var customLimits = Options.Create(new WalletLimitSettings
        {
            MinWithdrawAmount = 200_000m,
            MaxWithdrawAmount = 5_000_000m
        });
        var withdrawValidator = new CreateWithdrawCommandValidator(customLimits);

        var belowMin = withdrawValidator.Validate(new CreateWithdrawCommand(
            150_000m, "VCB", "Vietcombank", "0123456789", "NGUYEN VAN A", null, Guid.NewGuid()));
        var withinRange = withdrawValidator.Validate(new CreateWithdrawCommand(
            200_000m, "VCB", "Vietcombank", "0123456789", "NGUYEN VAN A", null, Guid.NewGuid()));
        var aboveMax = withdrawValidator.Validate(new CreateWithdrawCommand(
            6_000_000m, "VCB", "Vietcombank", "0123456789", "NGUYEN VAN A", null, Guid.NewGuid()));

        belowMin.IsValid.Should().BeFalse();
        withinRange.IsValid.Should().BeTrue();
        aboveMax.IsValid.Should().BeFalse();

        // 2. SubmitEkycCommandValidator honors custom UploadLimitSettings
        var ekycValidator = new SubmitEkycCommandValidator(Options.Create(new UploadLimitSettings
        {
            EkycMaxFileBytes = 1024
        }));

        var oversizedFile = new Mock<IFormFile>();
        oversizedFile.Setup(f => f.FileName).Returns("front.jpg");
        oversizedFile.Setup(f => f.Length).Returns(2048);

        var validFile = new Mock<IFormFile>();
        validFile.Setup(f => f.FileName).Returns("selfie.jpg");
        validFile.Setup(f => f.Length).Returns(512);

        var ekycResult = ekycValidator.Validate(new SubmitEkycVerificationCommand(
            FrontCardImage: oversizedFile.Object,
            BackCardImage: null,
            SelfieImage: validFile.Object,
            UserId: Guid.NewGuid()));
        ekycResult.IsValid.Should().BeFalse();

        // 3. SimTransferMappingHelper calculates platform fee from injected fee ratio
        SimTransferMappingHelper.CalculatePlatformFee(10_000_000m, 0.08m).Should().Be(800_000m);

        // 4. UserPinService honors custom HashingIterations & LockMinutes from SecurityPolicySettings
        var pinService = new UserPinService(
            Mock.Of<IUnitOfWork>(),
            Options.Create(new SecurityPolicySettings
            {
                UserPinHashingIterations = 25_000,
                UserPinMaxFailedAttempts = 3,
                UserPinLockMinutes = 20
            }));
        var hash = pinService.HashPin("246810");
        hash.Should().StartWith("25000.");
        pinService.VerifyPinHash("246810", hash).Should().BeTrue();
    }
}
