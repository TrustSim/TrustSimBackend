using Amazon;
using Amazon.S3;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using StackExchange.Redis;
using TrustSimBackend.Application.Ai.Plugins;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Interceptors;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Services.Ai;
using TrustSimBackend.Infrastructure.Services.Financial;
using TrustSimBackend.Infrastructure.Services.Hsm;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Infrastructure.Workers.Auction;
using TrustSimBackend.Infrastructure.Workers.Auction.DelayJobs;
using TrustSimBackend.Infrastructure.Workers.Financial;
using TrustSimBackend.Infrastructure.Workers.Storage;
using TrustSimBackend.Infrastructure.Workers.Trade;

namespace TrustSimBackend.Infrastructure;

/// <summary>
/// Extension method để đăng ký toàn bộ dịch vụ tầng Infrastructure vào DI Container.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructureServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // ─── 1. Cấu hình Option Settings ──────────────────────────────────────────
        services.Configure<SePaySettings>(configuration.GetSection(SePaySettings.SectionName));
        services.Configure<EmailSettings>(configuration.GetSection(EmailSettings.SectionName));
        services.Configure<SpeedSmsSettings>(configuration.GetSection(SpeedSmsSettings.SectionName));
        services.Configure<AwsRekognitionSettings>(configuration.GetSection(AwsRekognitionSettings.SectionName));
        services.Configure<GeminiSettings>(configuration.GetSection(GeminiSettings.SectionName));
        services.Configure<SellerDepositSettings>(configuration.GetSection(SellerDepositSettings.SectionName));
        services.Configure<TradeDeadlineSettings>(configuration.GetSection(TradeDeadlineSettings.SectionName));
        services.Configure<SupabaseSettings>(configuration.GetSection("Supabase"));
        services.Configure<MinioSettings>(configuration.GetSection(MinioSettings.SectionName));
        services.Configure<SmartCaSettings>(configuration.GetSection(SmartCaSettings.SectionName));
        services.Configure<SoftHsmSettings>(configuration.GetSection(SoftHsmSettings.SectionName));
        services.Configure<AuthCookieSettings>(configuration.GetSection(AuthCookieSettings.SectionName));
        services.AddHttpClient();
        services.AddOptions<TrustSimBackend.Application.Features.Auction.Alerts.AuctionAlertSettings>()
            .Bind(configuration.GetSection("AuctionAlerts"))
            .Validate(x => x.MaxPreferences is > 0 and <= 100 && x.DailyLimit > 0 && x.MinGapHours is >= 0 and <= 24
                && x.MinRemainingMinutes >= 0 && x.BatchSize is > 0 and <= 500 && x.BatchesPerTick is > 0 and <= 100, "Invalid auction alert settings.").ValidateOnStart();
        services.AddScoped<TrustSimBackend.Application.Features.Auction.Alerts.IAuctionAlertService, AuctionAlertService>();
        services.AddScoped<AuctionAlertProcessor>();
        services.AddHostedService<AuctionAlertWorker>();
        services.AddHostedService<AuctionAlertRealtimeWorker>();

        // ─── 1.1. Cấu hình Redis ConnectionMultiplexer Singleton ───────────────────
        var redisConn = configuration.GetConnectionString("Redis") ?? configuration["Redis:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(redisConn))
        {
            services.AddSingleton<IConnectionMultiplexer>(sp =>
            {
                var configOptions = ConfigurationOptions.Parse(redisConn);
                configOptions.AbortOnConnectFail = false;
                configOptions.ConnectTimeout = 10000;
                configOptions.SyncTimeout = 10000;
                configOptions.KeepAlive = 60;
                return ConnectionMultiplexer.Connect(configOptions);
            });
        }

        // ─── 2. DbContext & Interceptors ──────────────────────────────────────────
        services.AddScoped<AuditableEntityInterceptor>();

        // DefaultConnection  → Pooled (PgBouncer) — dùng cho EF Core runtime queries
        services.AddDbContext<TrustSimDbContext>((sp, options) =>
        {
            options.UseNpgsql(
                configuration.GetConnectionString("DefaultConnection"),
                npgsql =>
                {
                    // Kích hoạt hỗ trợ pgvector trên PostgreSQL
                    npgsql.UseVector();

                    // Cho phép EF Core retry tự động khi Neon compute cold-start (~300ms)
                    // Retry standalone queries; explicit financial transactions must roll back as a unit.
                    // Dispute DB-only orchestration wraps the entire transaction in its execution strategy.
                    npgsql.ExecutionStrategy(deps => new TrustSimExecutionStrategy(deps));
                });

            // Đăng ký Interceptor ghi AuditLog và tự động hóa IAuditlog / ISoftDelete
            options.AddInterceptors(sp.GetRequiredService<AuditableEntityInterceptor>());
        });

        // ─── 2.1. ASP.NET Core Identity ──────────────────────────────────────────
        services.AddIdentity<UserAccount, IdentityRole<Guid>>(options =>
        {
            // Password Policy
            options.Password.RequireDigit = true;
            options.Password.RequireLowercase = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireNonAlphanumeric = true;
            options.Password.RequiredLength = 8;

            // Lockout Policy
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.AllowedForNewUsers = true;

            // User Policy
            options.User.RequireUniqueEmail = true;
            options.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@+ " +
                "aAàÀảẢãÃáÁạẠăĂằẰẳẲẵẴắẮặẶâÂầẦẩẨẫẪấẤậẬbBcCdDđĐeEèÈẻÈẽẼéÉẹẸêÊềỀểỂễỄếẾệỆfFgGhHiIìÌỉỈĩĨíÍịỊjJkKlLmMnNoOòÒỏỎõÕóÓọỌôÔồỒổỔỗỖốỐộỘơƠờỜởỞỡỠớỚợỢpPqQrRsStTuUùÙủỦũŨúÚụỤưƯừỪửỬữỮứỨựỰvVwWxXyYỳỲỷỶỹỸýÝỵỴzZ";
            options.SignIn.RequireConfirmedEmail = false;
        })
        .AddEntityFrameworkStores<TrustSimDbContext>()
        .AddDefaultTokenProviders();

        // Đăng ký PasswordHasher tùy biến hỗ trợ cả chuẩn Identity mới và tương thích ngược BCrypt cũ
        services.AddScoped<IPasswordHasher<UserAccount>, CustomIdentityPasswordHasher>();

        // ─── 3. UnitOfWork ───────────────────────────────────────────
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        // ─── 4. Repositories ─────────────────────────────────────────
        services.AddScoped<IUserAccountRepository, UserAccountRepository>();
        services.AddScoped<IIdentityVerificationRepository, IdentityVerificationRepository>();
        services.AddScoped<IWalletRepository, WalletRepository>();
        services.AddScoped<IWalletTransactionRepository, WalletTransactionRepository>();
        services.AddScoped<ISimCarrierRepository, SimCarrierRepository>();
        services.AddScoped<ISimCategoryRepository, SimCategoryRepository>();
        services.AddScoped<ISimCategoryMappingRepository, SimCategoryMappingRepository>();
        services.AddScoped<IPhonePrefixRepository, PhonePrefixRepository>();
        services.AddScoped<ISimNumberRepository, SimNumberRepository>();
        services.AddScoped<ISimRepository, SimRepository>();
        services.AddScoped<ISimOwnershipRepository, SimOwnershipRepository>();
        services.AddScoped<ISimVerificationRepository, SimVerificationRepository>();
        services.AddScoped<ISimMasterDataRepository, SimMasterDataRepository>();
        services.AddScoped<IAuctionRepository, AuctionRepository>();
        services.AddScoped<IBidRepository, BidRepository>();
        services.AddScoped<ITradeTransactionRepository, TradeTransactionRepository>();
        services.AddScoped<ITransferProofReviewRepository, TransferProofReviewRepository>();
        services.AddScoped<TrustSimBackend.Application.Features.Dispute.IDisputeWorkflow, DisputeWorkflowService>();
        services.AddScoped<TrustSimBackend.Application.Features.Dispute.IDisputeSettlementService, DisputeSettlementService>();
        services.AddOptions<TrustSimBackend.Application.Features.Dispute.DisputeReviewSettings>()
            .Bind(configuration.GetSection("DisputeReview"))
            .Validate(x => x.SlaHours > 0 && x.AftercareDays > 0, "Dispute SLA/window must be positive.").ValidateOnStart();
        services.AddScoped<DisputeOutboxProcessor>();
        services.AddHostedService<DisputeMaintenanceWorker>();
        services.AddScoped<Workers.Trade.ITransferProofOutboxProcessor, Workers.Trade.TransferProofOutboxProcessor>();
        services.AddHostedService<Workers.Trade.TransferProofOutboxBackgroundWorker>();
        services.AddScoped<IDisputeTicketRepository, DisputeTicketRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IDocumentRepository, DocumentRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IFormatRhythmRepository, FormatRhythmRepository>();
        services.AddScoped<IAuditLogRepository, AuditLogRepository>();

        // AI & RAG Repositories
        services.AddScoped<IDocumentChunkRepository, DocumentChunkRepository>();
        services.AddScoped<ISimValuationRepository, SimValuationRepository>();
        services.AddScoped<IAiConsultationSessionRepository, AiConsultationSessionRepository>();
        services.AddScoped<IAiTelemetryRepository, AiTelemetryRepository>();

        // Financial Double-Entry Ledger Repositories
        services.AddScoped<ILedgerJournalRepository, LedgerJournalRepository>();
        services.AddScoped<ILedgerEntryRepository, LedgerEntryRepository>();
        services.AddScoped<IPaymentIntentRepository, PaymentIntentRepository>();
        services.AddScoped<IEscrowRepository, EscrowRepository>();
        services.AddScoped<IAuctionTransactionRepository, AuctionTransactionRepository>();

        // Enterprise Chat Repositories (Direct & Support)
        services.AddScoped<IChatConversationRepository, ChatConversationRepository>();
        services.AddScoped<IChatMessageRepository, ChatMessageRepository>();

        // ─── 5. Infrastructure Services ──────────────────────────────
        services.AddHttpContextAccessor();
        services.AddSingleton<ISystemClock, SystemClock>();
        services.Configure<TransferProofReviewSettings>(configuration.GetSection(TransferProofReviewSettings.SectionName));
        services.AddScoped<ITelcoVerificationService, MockTelcoVerificationService>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<IPasswordHasher, PasswordHasher>();
        services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();
        services.AddScoped<ICookieService, CookieService>();
        services.AddScoped<ISePayService, SePayService>();
        services.AddSingleton<ITokenBlacklistService, TokenBlacklistService>();

        // Financial Integrity & Cryptographic Ledger Engine (Universal SoftHSMv2 or Local ECDSA Fallback)
        var softHsmConfig = configuration.GetSection(SoftHsmSettings.SectionName).Get<SoftHsmSettings>();
        var enableRemoteHsm = softHsmConfig?.EnableRemoteHsm ?? true;

        if (enableRemoteHsm)
        {
            services.AddSingleton<IFinancialSigningService, SoftHsmFinancialSigningService>();
        }
        else
        {
            services.AddSingleton<IFinancialSigningService, EcdsaFinancialSigningService>();
        }

        // Universal SoftHSMv2 Microservice Client
        services.AddHttpClient<ISoftHsmClient, SoftHsmClient>((sp, client) =>
        {
            var settings = sp.GetRequiredService<IOptions<SoftHsmSettings>>().Value;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                client.BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/");
            }
            client.Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds > 0 ? settings.TimeoutSeconds : 60);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
            EnableMultipleHttp2Connections = true
        });

        // Anti-Sleep KeepAlive Worker for Cloud PaaS
        services.AddHostedService<HsmKeepAliveBackgroundService>();
        services.AddScoped<ILedgerService, DoubleEntryLedgerService>();
        services.AddScoped<IAuctionSettlementScopeFactory, AuctionSettlementScopeFactory>();
        services.AddScoped<ILedgerIntegrityVerifier, LedgerIntegrityVerifier>();
        services.AddScoped<IIdempotencyService, IdempotencyService>();
        services.AddScoped<IMockBankPayoutGatewayService, MockBankPayoutGatewayService>();
        services.AddHostedService<LedgerIntegrityCheckWorker>();

        // Real-time Auction Delay Queue, Split Workers & Job Handlers (Redis ZSET + WakeUp Timer)
        services.AddSingleton<IAuctionDelayQueueService, RedisDelayQueueService>();
        services.AddScoped<SellerListingDepositHelper>();
        services.AddScoped<IAuctionDelayJobHandler, AuctionPreWarmAndStartJobHandler>();
        services.AddScoped<IAuctionDelayJobHandler, DutchPriceDropJobHandler>();
        services.AddScoped<IAuctionDelayJobHandler, AuctionEndJobHandler>();
        services.AddScoped<IAuctionDelayJobHandler, SettlementDeadlineJobHandler>();
        services.AddScoped<IAuctionDelayJobHandler, TradeDeadlineJobHandler>();

        services.AddHostedService<LiveAuctionSchedulerWorker>();
        services.AddHostedService<PostAuctionDeadlineWorker>();
        services.AddHostedService<AuctionDatabaseSyncWorker>();

        // Redis In-Memory Hot State Engine, Lua Script & Write-Behind Persistence Worker
        services.AddSingleton<IRedisAuctionCacheService, RedisAuctionCacheService>();
        services.AddHostedService<AuctionBidPersistenceWorker>();

        // Multi-Channel Notification Dispatcher & Trade Deadline Reminders
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<ITradeDeadlineReminderService, TradeDeadlineReminderService>();
        services.AddHostedService<TradeDeadlineReminderWorker>();

        // Digital Contract, PAdES Signing, VNPT SmartCA, In-App SoftHSM Mobile Signing & Cross-Device PDF Font Validator Services
        services.AddScoped<IPdfContractService, PdfContractService>();
        services.AddScoped<IPdfSigningService, PdfSigningService>();
        services.AddScoped<IPdfFontValidatorService, PdfFontValidatorService>();
        services.AddScoped<IContractSigningQueueService, ContractSigningQueueService>();
        services.AddHostedService<PdfSigningBackgroundWorker>();

        services.AddScoped<IUserPinService, UserPinService>();
        services.AddScoped<IUserSigningEligibilityService, UserSigningEligibilityService>();
        services.AddSingleton<IHandwrittenSignatureMatcher, HandwrittenSignatureMatcher>();
        services.AddScoped<IUserMobileSigningService, SoftHsmMobileSigningService>();

        services.AddSingleton<ISmartCaSessionStore, RedisSmartCaSessionStore>();
        services.AddSingleton<ISmartCaSignatureVerifier, SmartCaSignatureVerifier>();
        services.AddHttpClient<ISmartCaService, SmartCaService>((sp, client) =>
        {
            var settings = sp.GetRequiredService<IOptions<SmartCaSettings>>().Value;
            var timeoutSeconds = settings.TimeoutSeconds > 0 ? settings.TimeoutSeconds : 15;
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        });

        // ─── 6. Bulk Operations & File Services (CSV/Excel) ──────────
        services.AddScoped<IBulkDataService, BulkDataService>();
        services.AddScoped<ICsvService, CsvService>();
        services.AddScoped<IExcelService, ExcelService>();

        // ─── 7. Email Service ────────────────────────────────────────
        services.AddScoped<IEmailService, EmailService>();

        // ─── 8. SpeedSMS & OTP Services ──────────────────────────────
        services.AddHttpClient<ISpeedSmsService, SpeedSmsService>();
        services.AddScoped<IOtpService, OtpService>();

        // ─── 9. AWS Rekognition, Gemini Vision OCR & MinIO S3 Storage Services ───
        services.AddScoped<IAwsRekognitionService, AwsRekognitionService>();
        services.AddHttpClient<IGoogleVisionService, GoogleVisionService>((sp, client) =>
        {
            var geminiSettings = sp.GetRequiredService<IOptions<GeminiSettings>>().Value;
            var timeoutSeconds = geminiSettings.TimeoutSeconds > 0 ? geminiSettings.TimeoutSeconds : 60;
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        });
        services.AddSingleton<IAmazonS3>(sp =>
        {
            AWSConfigsS3.UseSignatureVersion4 = true;
            var minioSettings = sp.GetRequiredService<IOptions<MinioSettings>>().Value;
            var s3Config = new AmazonS3Config
            {
                ServiceURL = minioSettings.Endpoint,
                ForcePathStyle = true,
                UseHttp = !minioSettings.UseSsl,
                AuthenticationRegion = "us-east-1",
                SignatureVersion = "4"
            };
            return new AmazonS3Client(minioSettings.AccessKey, minioSettings.SecretKey, s3Config);
        });
        services.AddScoped<ICloudStorageService, CloudStorageService>();
        services.AddHostedService<ChatImageCleanupBackgroundService>();
        services.AddScoped<IPkiKeyService, PkiKeyService>();

        // ─── 10. AI & RAG Pipeline Services (Semantic Kernel & Gemini) ───────────
        services.Configure<SimValuationOptions>(configuration.GetSection(SimValuationOptions.SectionName));
        services.AddScoped<ISimFeatureExtractor, SimFeatureExtractor>();
        services.AddScoped<ISimValuationMathEngine, SimValuationMathEngine>();
        services.AddScoped<ISimValuationProgressSink, ScopedSimValuationProgressSink>();
        services.AddSingleton<ISimValuationJobCoordinator, SimValuationJobCoordinator>();
        services.AddHttpClient<IExternalSimMarketSearchService, GeminiExternalSimMarketSearchService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddScoped<ITextChunkerService, TextChunkerService>();
        services.AddHttpClient<IWebCrawlerService, WebCrawlerService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
        });

        // 9 Native Semantic Kernel Plugins
        services.AddScoped<SimInventoryPlugin>();
        services.AddScoped<FengShuiKnowledgePlugin>();
        services.AddScoped<SimCadencePlugin>();
        services.AddScoped<AuctionPlugin>();
        services.AddScoped<TradeAndEscrowPlugin>();
        services.AddScoped<UserWalletPlugin>();
        services.AddScoped<SimValuationPlugin>();
        services.AddScoped<SimMarketHistoryPlugin>();
        services.AddScoped<CarrierPolicyPlugin>();

        // Semantic Kernel Core Registration
        services.AddTransient<Kernel>(sp =>
        {
            var geminiOptions = sp.GetRequiredService<IOptions<GeminiSettings>>().Value;
            var builder = Kernel.CreateBuilder();

            if (!string.IsNullOrWhiteSpace(geminiOptions.ApiKey))
            {
                var endpointUri = !string.IsNullOrWhiteSpace(geminiOptions.BaseUrl)
                    ? new Uri(geminiOptions.BaseUrl)
                    : new Uri("https://generativelanguage.googleapis.com/v1beta/openai/");

                var chatModel = !string.IsNullOrWhiteSpace(geminiOptions.ChatModel)
                    ? geminiOptions.ChatModel
                    : "gemini-3-flash-preview";

#pragma warning disable SKEXP0010
                builder.AddOpenAIChatCompletion(
                    modelId: chatModel,
                    apiKey: geminiOptions.ApiKey,
                    endpoint: endpointUri
                );
#pragma warning restore SKEXP0010
            }

            // Đăng ký 9 Native Plugins vào Kernel
            builder.Plugins.AddFromObject(sp.GetRequiredService<SimInventoryPlugin>(), "SimInventoryPlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<FengShuiKnowledgePlugin>(), "FengShuiKnowledgePlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<SimCadencePlugin>(), "SimCadencePlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<AuctionPlugin>(), "AuctionPlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<TradeAndEscrowPlugin>(), "TradeAndEscrowPlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<UserWalletPlugin>(), "UserWalletPlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<SimValuationPlugin>(), "SimValuationPlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<SimMarketHistoryPlugin>(), "SimMarketHistoryPlugin");
            builder.Plugins.AddFromObject(sp.GetRequiredService<CarrierPolicyPlugin>(), "CarrierPolicyPlugin");

            return builder.Build();
        });

        services.AddHttpClient<IGeminiEmbeddingService, GeminiEmbeddingService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddSingleton<IAiCacheService, RedisAndMemoryAiCacheService>();
        services.AddSingleton<IAiAuthorizationService, AiAuthorizationService>();
        services.AddSingleton<IAiGuardrailService, AiGuardrailService>();
        services.AddSingleton<IAiRouterService, AiRouterService>();
        services.AddSingleton<IMcpToolServer, McpToolServer>();
        services.AddSingleton<IAiTelemetryAndEvalService, AiTelemetryAndEvalService>();
        services.AddScoped<ISemanticKernelAgentService, SemanticKernelAgentService>();
        services.AddScoped<IRagRetrievalService, RagRetrievalService>();
        services.AddScoped<IDocumentIngestionService, DocumentIngestionService>();

        return services;
    }
}
