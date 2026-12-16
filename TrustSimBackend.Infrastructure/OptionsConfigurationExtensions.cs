using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Alerts;
using TrustSimBackend.Application.Features.Dispute;
using TrustSimBackend.Infrastructure.Services;

namespace TrustSimBackend.Infrastructure;

/// <summary>
/// Đăng ký tập trung toàn bộ lớp Options POCO và ràng buộc ValidateOnStart từ appsettings.json / Environment.
/// </summary>
public static class OptionsConfigurationExtensions
{
    public static IServiceCollection AddAppOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<JwtSettings>()
            .Bind(configuration.GetSection(JwtSettings.SectionName))
            .Validate(x => !string.IsNullOrWhiteSpace(x.SecretKey)
                && x.SecretKey.Length >= 32
                && x.AccessTokenExpiryMinutes > 0
                && x.RefreshTokenExpiryDays > 0,
                "JwtSettings invalid: SecretKey (>=32 chars) and positive expiry values are required.")
            .ValidateOnStart();

        services.AddOptions<AuthCookieSettings>()
            .Bind(configuration.GetSection(AuthCookieSettings.SectionName));

        services.AddOptions<CorsSettings>()
            .Bind(configuration.GetSection(CorsSettings.SectionName));

        services.AddOptions<FrontendSettings>()
            .Bind(configuration.GetSection(FrontendSettings.SectionName));

        services.AddOptions<SecurityPolicySettings>()
            .Bind(configuration.GetSection(SecurityPolicySettings.SectionName))
            .Validate(x => x.PasswordRequiredLength is >= 6 and <= 128
                && x.MaxFailedLoginAttempts > 0
                && x.DefaultLockoutMinutes > 0
                && x.UserPinMaxFailedAttempts > 0
                && x.UserPinLockMinutes > 0
                && x.UserPinHashingIterations >= 10_000
                && x.HsmPublicKeyCacheMinutes > 0
                && x.ContractOtpExpiryMinutes > 0,
                "SecurityPolicies settings must contain valid positive bounds.")
            .ValidateOnStart();

        services.AddOptions<PlatformFeeSettings>()
            .Bind(configuration.GetSection(PlatformFeeSettings.SectionName))
            .Validate(x => x.DefaultFeePercent is >= 0m and <= 0.50m,
                "PlatformFees:DefaultFeePercent must be in range [0, 0.50].")
            .ValidateOnStart();

        services.AddOptions<WalletLimitSettings>()
            .Bind(configuration.GetSection(WalletLimitSettings.SectionName))
            .Validate(x => x.MinDepositAmount > 0m
                && x.MinDepositAmount <= x.MaxDepositAmount
                && x.MinWithdrawAmount > 0m
                && x.MinWithdrawAmount <= x.MaxWithdrawAmount
                && x.AdminProfitMinWithdrawAmount > 0m
                && x.MaxLedgerCommandAmount > 0m
                && x.MaxEscrowCommandAmount >= x.MaxLedgerCommandAmount
                && x.MaxAllowedFeeRatio is > 0m and <= 1m,
                "WalletLimits settings contain invalid amount bounds.")
            .ValidateOnStart();

        services.AddOptions<SellerDepositSettings>()
            .Bind(configuration.GetSection(SellerDepositSettings.SectionName))
            .Validate(x => x.DepositRate is > 0m and <= 1m
                && x.MinDepositAmount > 0m
                && x.MinDepositAmount <= x.MaxDepositAmount,
                "SellerDepositSettings must define a positive rate (0..1] and Min <= Max.")
            .ValidateOnStart();

        services.AddOptions<AuctionDefaultSettings>()
            .Bind(configuration.GetSection(AuctionDefaultSettings.SectionName))
            .Validate(x => x.SellerCompensationRate is >= 0m and <= 1m
                && x.DefaultMarginPercentage is > 0m and <= 1m
                && x.DefaultMaxStepMultiplier >= 1
                && x.DefaultExtensionThresholdSeconds >= 0f
                && x.DefaultMaxSnipeExtensionsPerParticipant >= 0
                && x.DefaultPaymentGracePeriodHours > 0
                && x.DefaultSigningGracePeriodHours > 0
                && x.MinimumUniqueBiddersForRunnerUp >= 1
                && x.MaxPriceGapRatioForRunnerUp >= 1.0m,
                "AuctionDefaults settings contain invalid values.")
            .ValidateOnStart();

        services.AddOptions<AuctionAlertSettings>()
            .Bind(configuration.GetSection("AuctionAlerts"))
            .Validate(x => x.MaxPreferences is > 0 and <= 100
                && x.DailyLimit > 0
                && x.MinGapHours is >= 0 and <= 24
                && x.MinRemainingMinutes >= 0
                && x.BatchSize is > 0 and <= 500
                && x.BatchesPerTick is > 0 and <= 100,
                "Invalid auction alert settings.")
            .ValidateOnStart();

        services.AddOptions<TradeDeadlineSettings>()
            .Bind(configuration.GetSection(TradeDeadlineSettings.SectionName))
            .Validate(x => x.EscrowDeadlineHours > 0
                && x.SigningDeadlineHours > 0
                && x.CarrierTransferWaitHours > 0
                && x.TransferDeadlineDays > 0
                && x.LiquidationSigningDeadlineHours > 0
                && x.AutoEnforceGracePeriodHours > 0
                && x.ReminderCheckIntervalMinutes > 0,
                "TradeDeadlineSettings hours/days/intervals must be positive.")
            .ValidateOnStart();

        services.AddOptions<TransferProofReviewSettings>()
            .Bind(configuration.GetSection(TransferProofReviewSettings.SectionName))
            .Validate(x => x.SlaHours > 0, "TransferProofReview:SlaHours must be positive.")
            .ValidateOnStart();

        services.AddOptions<DisputeReviewSettings>()
            .Bind(configuration.GetSection("DisputeReview"))
            .Validate(x => x.SlaHours > 0 && x.AftercareDays > 0, "Dispute SLA/window must be positive.")
            .ValidateOnStart();

        services.AddOptions<SePaySettings>()
            .Bind(configuration.GetSection(SePaySettings.SectionName))
            .Validate(x => x.TransactionExpiryMinutes > 0, "SePay:TransactionExpiryMinutes must be positive.")
            .ValidateOnStart();

        services.AddOptions<EmailSettings>()
            .Bind(configuration.GetSection(EmailSettings.SectionName))
            .Validate(x => x.SmtpPort is > 0 and <= 65535 && x.TimeoutSeconds > 0,
                "EmailSettings port/timeout invalid.")
            .ValidateOnStart();

        services.AddOptions<SpeedSmsSettings>()
            .Bind(configuration.GetSection(SpeedSmsSettings.SectionName))
            .Validate(x => x.TimeoutSeconds > 0
                && x.OtpExpiryMinutes > 0
                && x.CooldownSeconds >= 0
                && x.MaxFailedAttempts > 0,
                "SpeedSms timeout/OTP limits must be valid.")
            .ValidateOnStart();

        services.AddOptions<AwsRekognitionSettings>()
            .Bind(configuration.GetSection(AwsRekognitionSettings.SectionName))
            .Validate(x => x.MinConfidenceThreshold is >= 0f and <= 100f
                && x.AutoApproveSimilarityThreshold is >= 0f and <= 100f
                && x.ManualReviewSimilarityThreshold is >= 0f and <= 100f,
                "AwsRekognitionSettings confidence/similarity thresholds must be in [0..100].")
            .ValidateOnStart();

        services.AddOptions<GeminiSettings>()
            .Bind(configuration.GetSection(GeminiSettings.SectionName))
            .Validate(x => x.TimeoutSeconds > 0
                && x.MarketSearchTimeoutSeconds > 0
                && x.WebCrawlerTimeoutSeconds > 0
                && x.EmbeddingTimeoutSeconds > 0
                && x.MaxAgentToolTurns > 0
                && x.MaxMessageLength > 0
                && x.SemanticCacheSimilarityThreshold is > 0 and <= 1.0,
                "GeminiSettings timeouts and thresholds must be valid.")
            .ValidateOnStart();

        services.AddOptions<NvidiaSettings>()
            .Bind(configuration.GetSection(NvidiaSettings.SectionName))
            .Validate(x => x.TimeoutSeconds > 0 && x.QuickCallTimeoutSeconds > 0 && x.StreamCallTimeoutSeconds > 0,
                "NvidiaSettings timeouts must be positive.")
            .ValidateOnStart();

        services.AddOptions<SimValuationOptions>()
            .Bind(configuration.GetSection(SimValuationOptions.SectionName))
            .Validate(x => x.StandardBasePrice > 0m
                && x.RegexMatchTimeoutMs > 0
                && x.JobCacheTtlHours > 0
                && x.JobInMemoryRetentionMinutes > 0
                && x.JobExecutionTimeoutSeconds > 0,
                "SimValuationOptions base price and timeouts must be positive.")
            .ValidateOnStart();

        services.AddOptions<SupabaseSettings>()
            .Bind(configuration.GetSection("Supabase"));

        services.AddOptions<MinioSettings>()
            .Bind(configuration.GetSection(MinioSettings.SectionName))
            .Validate(x => x.ChatImageExpirationDays > 0 && x.ChatImageCleanupIntervalMinutes > 0,
                "Minio chat retention days and cleanup interval must be positive.")
            .ValidateOnStart();

        services.AddOptions<DigitalSignatureSettings>()
            .Bind(configuration.GetSection(DigitalSignatureSettings.SectionName));

        services.AddOptions<SmartCaSettings>()
            .Bind(configuration.GetSection(SmartCaSettings.SectionName))
            .Validate(x => x.AppConfirmTimeoutSeconds > 0 && x.TimeoutSeconds > 0,
                "SmartCA timeouts must be positive.")
            .ValidateOnStart();

        services.AddOptions<SoftHsmSettings>()
            .Bind(configuration.GetSection(SoftHsmSettings.SectionName))
            .Validate(x => x.TimeoutSeconds > 0 && x.RetryCount >= 0,
                "SoftHsm timeout must be positive and retry count non-negative.")
            .ValidateOnStart();

        services.AddOptions<WorkerScheduleSettings>()
            .Bind(configuration.GetSection(WorkerScheduleSettings.SectionName))
            .Validate(x => x.LedgerAuditIntervalMinutes > 0
                && x.LedgerAuditInitialDelaySeconds >= 0
                && x.AuctionDbSyncIntervalSeconds > 0
                && x.LiveSchedulerIdleWaitSeconds > 0
                && x.PostAuctionIdleWaitSeconds > 0
                && x.AuctionAlertPollSeconds > 0
                && x.HsmKeepAlivePingMinutes > 0
                && x.TransferProofOutboxLeaseMinutes > 0
                && x.TransferProofOutboxMaxBackoffSeconds > 0
                && x.ChatCleanupInitialDelaySeconds >= 0
                && x.TradeReminderInitialDelaySeconds >= 0,
                "WorkerSchedules intervals must be positive.")
            .ValidateOnStart();

        services.AddOptions<UploadLimitSettings>()
            .Bind(configuration.GetSection(UploadLimitSettings.SectionName))
            .Validate(x => x.EkycMaxFileBytes > 0
                && x.AvatarMaxFileBytes > 0
                && x.CatalogImportMaxFileBytes > 0
                && x.ChatAttachmentMaxFileBytes > 0,
                "UploadLimits byte caps must be positive.")
            .ValidateOnStart();

        services.AddOptions<QueryLimitSettings>()
            .Bind(configuration.GetSection(QueryLimitSettings.SectionName))
            .Validate(x => x.DefaultPageSize > 0
                && x.MaxPageSize >= x.DefaultPageSize
                && x.ChatMessagesDefaultPageSize > 0
                && x.BroadcastNotificationBatchSize > 0
                && x.AdminTradeExportMaxPageSize > 0
                && x.LedgerAuditEntryBatchSize > 0
                && x.LedgerAuditWalletBatchSize > 0
                && x.LedgerAuditJournalBatchSize > 0
                && x.ManualChainVerifyMaxLimit > 0,
                "QueryLimits must contain positive bounds and MaxPageSize >= DefaultPageSize.")
            .ValidateOnStart();

        services.AddOptions<SignalRSettings>()
            .Bind(configuration.GetSection(SignalRSettings.SectionName))
            .Validate(x => x.KeepAliveSeconds > 0, "SignalR:KeepAliveSeconds must be positive.")
            .ValidateOnStart();

        services.AddOptions<DemoSettings>()
            .Bind(configuration.GetSection(DemoSettings.SectionName));

        return services;
    }
}
