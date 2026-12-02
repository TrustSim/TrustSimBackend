using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Workers.Trade;

/// <summary>
/// Lỗi không thể tự phục hồi khi niêm phong hợp đồng PDF (thiếu/sai bằng chứng SmartCA, sai hash tài liệu, payload hỏng).
/// Worker sẽ chuyển job sang hàng đợi xử lý thủ công (dead-letter) thay vì thử lại vô hạn.
/// </summary>
public sealed class ContractSealingPermanentException : InvalidOperationException
{
    public ContractSealingPermanentException(string message) : base(message) { }
    public ContractSealingPermanentException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Kết quả xử lý một bản ghi trong Redis Stream niêm phong hợp đồng.
/// </summary>
public enum SealingJobOutcome
{
    Succeeded,
    RetryPending,
    MovedToManualRecovery
}

/// <summary>
/// Background Service tiêu thụ các task ký số hợp đồng bất đồng bộ từ Redis Stream "stream:contracts:sign".
/// Đảm bảo tính toàn vẹn với cơ chế Consumer Group, chỉ ACK sau khi thành công, retry lỗi tạm thời và dead-letter cho lỗi không thể tự phục hồi.
/// </summary>
public class PdfSigningBackgroundWorker : BackgroundService
{
    private readonly ILogger<PdfSigningBackgroundWorker> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IConnectionMultiplexer? _redis;

    public const string StreamKey = "stream:contracts:sign";
    public const string GroupName = "group:pdf_signers";
    public const string ConsumerName = "worker-1";
    public const string DeadLetterStreamKey = "stream:contracts:sign:dlq";
    public const string ManualRecoveryHashKey = "contracts:sign:manual-recovery";
    public const string RetryKeyPrefix = "contracts:sign:attempts:";
    public const string NotificationOutboxStreamKey = "stream:contracts:sign:notifications";
    public const string NotificationOutboxGroupName = "group:pdf_sign_notifications";
    public const string NotificationSentKeyPrefix = "contracts:sign:notified:";
    public const string NotificationRetryKeyPrefix = "contracts:sign:notif:attempts:";
    public const int MaxTransientRetries = 3;

    public PdfSigningBackgroundWorker(
        ILogger<PdfSigningBackgroundWorker> logger,
        IServiceProvider serviceProvider,
        IConfiguration configuration,
        IConnectionMultiplexer? redis = null)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _redis = redis;

        if (_redis == null)
        {
            var redisConnection = configuration.GetConnectionString("Redis") ?? configuration["Redis:ConnectionString"];
            if (!string.IsNullOrWhiteSpace(redisConnection))
            {
                try
                {
                    var configOptions = ConfigurationOptions.Parse(redisConnection);
                    configOptions.AbortOnConnectFail = false;
                    configOptions.ConnectTimeout = 10000;
                    configOptions.SyncTimeout = 10000;
                    configOptions.KeepAlive = 60;
                    _redis = ConnectionMultiplexer.Connect(configOptions);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[PdfSigningWorker] Không thể kết nối Redis Stream từ cấu hình.");
                }
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_redis == null)
        {
            _logger.LogWarning("[PdfSigningWorker] Redis chưa được khởi tạo. Worker sẽ ở trạng thái chờ.");
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) { }
            return;
        }

        var db = _redis.GetDatabase();

        try
        {
            await db.StreamCreateConsumerGroupAsync(StreamKey, GroupName, StreamPosition.Beginning, createStream: true);
        }
        catch { /* Group đã tồn tại */ }

        try
        {
            await db.StreamCreateConsumerGroupAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, StreamPosition.Beginning, createStream: true);
        }
        catch { /* Group đã tồn tại */ }

        _logger.LogInformation("[PdfSigningWorker] Khởi động bộ tiêu thụ Redis Stream '{Key}' và outbox thông báo '{OutboxKey}'...", StreamKey, NotificationOutboxStreamKey);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var entries = await db.StreamReadGroupAsync(StreamKey, GroupName, ConsumerName, "0", count: 5);
                if (entries == null || entries.Length == 0)
                {
                    entries = await db.StreamReadGroupAsync(StreamKey, GroupName, ConsumerName, ">", count: 5);
                }

                var hadRetryPending = false;
                if (entries != null && entries.Length > 0)
                {
                    foreach (var entry in entries)
                    {
                        var outcome = await HandleStreamEntryAsync(db, entry, stoppingToken);
                        if (outcome == SealingJobOutcome.RetryPending)
                        {
                            hadRetryPending = true;
                        }
                    }
                }

                var processedOutbox = await ProcessNotificationOutboxAsync(db, stoppingToken);

                if ((entries == null || entries.Length == 0) && processedOutbox == 0)
                {
                    await Task.Delay(1000, stoppingToken);
                    continue;
                }

                if (hadRetryPending)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "[PdfSigningWorker] Lỗi tiêu thụ task từ Redis Stream.");
                try
                {
                    await db.StreamCreateConsumerGroupAsync(StreamKey, GroupName, StreamPosition.Beginning, createStream: true);
                    await db.StreamCreateConsumerGroupAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, StreamPosition.Beginning, createStream: true);
                }
                catch { }
                await Task.Delay(2000, stoppingToken);
            }
        }
    }

    /// <summary>
    /// Xử lý một bản ghi từ Redis Stream với chính sách:
    /// - Chỉ XACK sau khi niêm phong thành công.
    /// - Lỗi tạm thời (mất kết nối Redis/storage/DB) giữ nguyên pending để retry đến MaxTransientRetries.
    /// - Lỗi không thể tự phục hồi (hoặc quá số lần retry) được chuyển sang dead-letter stream và bảng trạng thái xử lý thủ công rồi mới XACK.
    /// </summary>
    public async Task<SealingJobOutcome> HandleStreamEntryAsync(
        IDatabase db,
        StreamEntry entry,
        CancellationToken ct)
    {
        var tradeIdStr = entry.Values.FirstOrDefault(v => v.Name == "tradeId").Value.ToString();
        var isAutoEnforcedStr = entry.Values.FirstOrDefault(v => v.Name == "isAutoEnforced").Value.ToString();
        bool.TryParse(isAutoEnforcedStr, out var isAutoEnforced);

        if (!Guid.TryParse(tradeIdStr, out var tradeId))
        {
            _logger.LogError("[PdfSigningWorker] Entry {EntryId} có tradeId không hợp lệ: '{TradeId}'. Chuyển sang xử lý thủ công.", entry.Id, tradeIdStr);
            await MoveToManualRecoveryAsync(db, entry, Guid.Empty, isAutoEnforced, 1, "INVALID_PAYLOAD", $"tradeId không hợp lệ: '{tradeIdStr}'");
            await db.StreamAcknowledgeAsync(StreamKey, GroupName, entry.Id);
            return SealingJobOutcome.MovedToManualRecovery;
        }

        var retryKey = $"{RetryKeyPrefix}{entry.Id}";

        try
        {
            await ProcessContractSigningAsync(tradeId, isAutoEnforced, db, ct);

            try
            {
                await db.KeyDeleteAsync(retryKey);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "[PdfSigningWorker] Không thể xóa bộ đếm retry cho entry {EntryId}.", entry.Id);
            }

            await db.StreamAcknowledgeAsync(StreamKey, GroupName, entry.Id);
            return SealingJobOutcome.Succeeded;
        }
        catch (ContractSealingPermanentException ex)
        {
            _logger.LogError(
                ex,
                "[PdfSigningWorker] Lỗi không thể tự phục hồi khi niêm phong Trade {TradeId} (entry {EntryId}). Chuyển sang hàng đợi xử lý thủ công.",
                tradeId,
                entry.Id);

            await MoveToManualRecoveryAsync(db, entry, tradeId, isAutoEnforced, 1, "PERMANENT_FAILURE", ex.Message);
            try { await db.KeyDeleteAsync(retryKey); } catch { /* best-effort */ }
            await db.StreamAcknowledgeAsync(StreamKey, GroupName, entry.Id);
            return SealingJobOutcome.MovedToManualRecovery;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            long attempts;
            try
            {
                attempts = await db.StringIncrementAsync(retryKey);
                await db.KeyExpireAsync(retryKey, TimeSpan.FromHours(24));
            }
            catch (Exception redisEx)
            {
                _logger.LogWarning(
                    redisEx,
                    "[PdfSigningWorker] Không thể cập nhật bộ đếm retry trên Redis cho Trade {TradeId} (entry {EntryId}). Giữ pending không ACK.",
                    tradeId,
                    entry.Id);
                return SealingJobOutcome.RetryPending;
            }

            if (attempts >= MaxTransientRetries)
            {
                _logger.LogError(
                    ex,
                    "[PdfSigningWorker] Niêm phong Trade {TradeId} (entry {EntryId}) thất bại tạm thời quá {MaxRetries} lần. Chuyển sang hàng đợi xử lý thủ công.",
                    tradeId,
                    entry.Id,
                    MaxTransientRetries);

                await MoveToManualRecoveryAsync(db, entry, tradeId, isAutoEnforced, (int)attempts, "RETRY_EXHAUSTED", ex.Message);
                try { await db.KeyDeleteAsync(retryKey); } catch { /* best-effort */ }
                await db.StreamAcknowledgeAsync(StreamKey, GroupName, entry.Id);
                return SealingJobOutcome.MovedToManualRecovery;
            }

            _logger.LogWarning(
                ex,
                "[PdfSigningWorker] Lỗi tạm thời khi niêm phong Trade {TradeId} (entry {EntryId}, lần thử {Attempt}/{MaxRetries}). Không ACK, sẽ thử lại.",
                tradeId,
                entry.Id,
                attempts,
                MaxTransientRetries);

            return SealingJobOutcome.RetryPending;
        }
    }

    private static async Task MoveToManualRecoveryAsync(
        IDatabase db,
        StreamEntry entry,
        Guid tradeId,
        bool isAutoEnforced,
        int attempts,
        string failureType,
        string reason)
    {
        var failedAtUtc = DateTime.UtcNow.ToString("O");
        var dlqEntries = new NameValueEntry[]
        {
            new("originalEntryId", entry.Id.ToString()),
            new("tradeId", tradeId.ToString()),
            new("isAutoEnforced", isAutoEnforced.ToString()),
            new("failureType", failureType),
            new("status", "MANUAL_RECOVERY_REQUIRED"),
            new("attempts", attempts.ToString()),
            new("reason", reason),
            new("failedAtUtc", failedAtUtc)
        };

        await db.StreamAddAsync(DeadLetterStreamKey, dlqEntries);

        var recoveryRecord = JsonSerializer.Serialize(new
        {
            OriginalEntryId = entry.Id.ToString(),
            TradeId = tradeId,
            IsAutoEnforced = isAutoEnforced,
            FailureType = failureType,
            Status = "MANUAL_RECOVERY_REQUIRED",
            Attempts = attempts,
            Reason = reason,
            FailedAtUtc = failedAtUtc
        });

        var hashField = tradeId != Guid.Empty ? tradeId.ToString() : entry.Id.ToString();
        await db.HashSetAsync(ManualRecoveryHashKey, hashField, recoveryRecord);
    }

    public Task ProcessContractSigningAsync(Guid tradeId, bool isAutoEnforced, CancellationToken ct)
        => ProcessContractSigningAsync(tradeId, isAutoEnforced, _redis?.GetDatabase(), ct);

    public async Task ProcessContractSigningAsync(Guid tradeId, bool isAutoEnforced, IDatabase? streamDb, CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var pdfContractService = scope.ServiceProvider.GetRequiredService<IPdfContractService>();
        var pdfSigner = scope.ServiceProvider.GetRequiredService<IPdfSigningService>();
        var cloudStorage = scope.ServiceProvider.GetRequiredService<ICloudStorageService>();
        var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
        var sessionStore = scope.ServiceProvider.GetService<ISmartCaSessionStore>();
        var signatureVerifier = scope.ServiceProvider.GetService<ISmartCaSignatureVerifier>();
        var mobileSigningService = scope.ServiceProvider.GetService<IUserMobileSigningService>();

        var trade = await unitOfWork.TradeTransactions.GetByIdAsync(tradeId, ct);
        if (trade == null) return;

        if (trade.TransferContract == null)
        {
            var newContract = new TransferContract
            {
                Id = Guid.NewGuid(),
                TradeTransactionId = trade.Id,
                ContractStatus = ContractStatus.DRAFT
            };
            await unitOfWork.TradeTransactions.AddTransferContractAsync(newContract, ct);
            trade.TransferContract = newContract;
        }

        // Idempotency guard: nếu hợp đồng đã được ký PAdES, upload và lưu CSDL thành công trước đó thì KHÔNG ký/upload/SaveChanges lại.
        var isAlreadySealed = trade.TransferContract.ContractStatus == ContractStatus.FULLY_SIGNED
            && !string.IsNullOrWhiteSpace(trade.TransferContract.DocumentUrl)
            && !string.IsNullOrWhiteSpace(trade.TransferContract.DocumentHash)
            && !string.IsNullOrWhiteSpace(trade.TransferContract.PadesSignatureSerial);

        string fileUrl;
        if (isAlreadySealed)
        {
            fileUrl = trade.TransferContract.DocumentUrl!;
            _logger.LogInformation(
                "[PdfSigningWorker] Hợp đồng {TradeCode} đã được niêm phong trước đó ({Url}). Bỏ qua bước ký và upload lại.",
                trade.TradeTransactionCode,
                fileUrl);
        }
        else
        {
            _logger.LogInformation("[PdfSigningWorker] Bắt đầu sinh và ký số Hợp đồng cho giao dịch {TradeCode}...", trade.TradeTransactionCode);

            var (rawPdfBytes, smartCaSignedHash) = await ResolveRawPdfBytesForSealingAsync(
                trade,
                isAutoEnforced,
                pdfContractService,
                sessionStore,
                signatureVerifier,
                mobileSigningService,
                ct);
            var stampBoxes = await pdfContractService.GetStampBoxesAsync(trade.Id, isAutoEnforced, ct);
            var sealReason = !string.IsNullOrWhiteSpace(smartCaSignedHash)
                ? $"Dấu niêm phong PAdES của nền tảng TrustSim xác nhận hợp đồng đã được Bên Mua và Bên Bán ký số VNPT SmartCA (SHA-256 tài liệu gốc: {smartCaSignedHash})"
                : "Dấu niêm phong PAdES của nền tảng TrustSim xác nhận chuyển nhượng quyền sử dụng số thuê bao viễn thông";

            var signResult = await pdfSigner.SignPdfPadesAsync(
                rawPdfBytes,
                sealReason,
                "Hà Nội, Việt Nam",
                stampBoxes,
                ct);

            var simPhone = trade.SimNumber?.PhoneNumber?.Replace("+", "") ?? "SIM";
            var fileName = $"HopDong_{trade.TradeTransactionCode}_{simPhone}_Signed.pdf";
            fileUrl = await cloudStorage.UploadImageBytesAsync(signResult.SignedPdfBytes, fileName, "contracts", "application/pdf", ct);

            trade.TransferContract.DocumentUrl = fileUrl;
            trade.TransferContract.DocumentHash = signResult.Sha256Hash;
            trade.TransferContract.PadesSignatureSerial = signResult.CertificateSerial;
            trade.TransferContract.PadesSignatureHash = signResult.Sha256Hash;
            trade.TransferContract.TsaTimestamp = signResult.TsaTimestamp;
            trade.TransferContract.TsaAuthority = signResult.TsaAuthority;
            trade.TransferContract.IsAutoEnforced = isAutoEnforced;
            trade.TransferContract.SealedAt = signResult.SignedAt;
            trade.TransferContract.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.BlockchainTxHash = $"0x{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{trade.TradeTransactionCode}_{signResult.Sha256Hash}_{signResult.SignedAt:O}"))).ToLowerInvariant()}";
            trade.TradeTransactionStatus = TradeTransactionStatus.PendingTransfer;

            await unitOfWork.SaveChangesAsync(ct);
            _logger.LogInformation("[PdfSigningWorker] ✅ Niêm phong PAdES thành công: {Url} (Hash: {Hash})", fileUrl, signResult.Sha256Hash);
        }

        var sealedMetadata = new
        {
            tradeId = trade.Id,
            tradeCode = trade.TradeTransactionCode,
            auctionId = trade.AuctionId,
            simNumber = trade.SimNumber?.PhoneNumber,
            documentUrl = fileUrl,
            transferDeadline = trade.TransferDeadline,
            isAutoEnforced,
            stage = "CONTRACT_SEALED"
        };

        var transferDeadlineHint = trade.TransferDeadline.HasValue
            ? $" trước {trade.TransferDeadline.Value.AddHours(7):HH:mm dd/MM/yyyy} (UTC+7)"
            : string.Empty;

        await DispatchSealedNotificationAsync(
            streamDb,
            unitOfWork,
            trade.Id,
            trade.BuyerId,
            "BUYER",
            "Hợp đồng đã được ký số niêm phong",
            $"Hợp đồng chuyển nhượng SIM {trade.SimNumber?.PhoneNumber} đã được hoàn tất ký số niêm phong PAdES X.509. Vui lòng bấm để xem và tải tệp tin PDF chính thức.",
            fileUrl,
            sealedMetadata,
            notificationService,
            ct);

        await DispatchSealedNotificationAsync(
            streamDb,
            unitOfWork,
            trade.Id,
            trade.SellerId,
            "SELLER",
            "Hợp đồng đã được ký số niêm phong",
            $"Hợp đồng chuyển nhượng SIM {trade.SimNumber?.PhoneNumber} đã được niêm phong PAdES X.509. Vui lòng tiến hành sang tên chính chủ cho người mua và nộp bằng chứng{transferDeadlineHint}.",
            fileUrl,
            sealedMetadata,
            notificationService,
            ct);
    }

    public static string BuildSealedNotificationIdempotencyKey(Guid tradeId, Guid recipientUserId)
        => $"CONTRACT_FULLY_SIGNED:TradeTransaction:{tradeId:N}:{recipientUserId:N}";

    private async Task DispatchSealedNotificationAsync(
        IDatabase? streamDb,
        IUnitOfWork unitOfWork,
        Guid tradeId,
        Guid recipientUserId,
        string role,
        string title,
        string message,
        string actionUrl,
        object metadata,
        INotificationService notificationService,
        CancellationToken ct)
    {
        var sentKey = $"{NotificationSentKeyPrefix}{tradeId}:{role}";
        if (streamDb != null)
        {
            try
            {
                // Redis marker chỉ là cache tăng tốc; tính chống trùng nguyên tử do khóa idempotency bền vững ở DB bảo đảm.
                if (await streamDb.KeyExistsAsync(sentKey))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PdfSigningWorker] Không thể kiểm tra cache Redis marker cho Trade {TradeId} ({Role}); tiếp tục qua đường chèn nguyên tử ở CSDL.", tradeId, role);
            }
        }

        var idempotencyKey = BuildSealedNotificationIdempotencyKey(tradeId, recipientUserId);

        try
        {
            await notificationService.TrySendIdempotentNotificationAsync(
                idempotencyKey,
                recipientUserId,
                NotificationType.CONTRACT_FULLY_SIGNED,
                title,
                message,
                actionUrl: actionUrl,
                referenceType: "TradeTransaction",
                referenceId: tradeId,
                metadata: metadata,
                sendEmail: true,
                cancellationToken: ct);

            if (streamDb != null)
            {
                try
                {
                    await streamDb.StringSetAsync(sentKey, DateTime.UtcNow.ToString("O"), TimeSpan.FromDays(30));
                }
                catch (Exception markEx)
                {
                    _logger.LogWarning(markEx, "[PdfSigningWorker] Không thể ghi cache Redis marker cho Trade {TradeId} ({Role}); khóa idempotency nguyên tử ở CSDL vẫn bảo vệ khi replay/chạy đồng thời.", tradeId, role);
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (streamDb == null)
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "[PdfSigningWorker] Gửi thông báo niêm phong cho {Role} của Trade {TradeId} thất bại sau khi đã lưu PDF. Đưa vào outbox để retry tách biệt.",
                role,
                tradeId);

            var outboxEntries = new NameValueEntry[]
            {
                new("tradeId", tradeId.ToString()),
                new("recipientUserId", recipientUserId.ToString()),
                new("role", role),
                new("title", title),
                new("message", message),
                new("actionUrl", actionUrl),
                new("metadataJson", JsonSerializer.Serialize(metadata)),
                new("enqueuedAtUtc", DateTime.UtcNow.ToString("O"))
            };

            await streamDb.StreamAddAsync(NotificationOutboxStreamKey, outboxEntries);
        }
    }

    /// <summary>
    /// Xử lý hàng đợi outbox thông báo tách biệt với bước niêm phong PDF.
    /// Đảm bảo thông báo lỗi được retry độc lập mà không ký/upload lại hợp đồng hay gửi trùng cho người đã nhận.
    /// </summary>
    public async Task<int> ProcessNotificationOutboxAsync(IDatabase db, CancellationToken ct)
    {
        var entries = await db.StreamReadGroupAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, ConsumerName, "0", count: 5);
        if (entries == null || entries.Length == 0)
        {
            entries = await db.StreamReadGroupAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, ConsumerName, ">", count: 5);
        }

        if (entries == null || entries.Length == 0)
        {
            return 0;
        }

        foreach (var entry in entries)
        {
            await HandleNotificationOutboxEntryAsync(db, entry, ct);
        }

        return entries.Length;
    }

    public async Task<SealingJobOutcome> HandleNotificationOutboxEntryAsync(
        IDatabase db,
        StreamEntry entry,
        CancellationToken ct)
    {
        var tradeIdStr = entry.Values.FirstOrDefault(v => v.Name == "tradeId").Value.ToString();
        var recipientUserIdStr = entry.Values.FirstOrDefault(v => v.Name == "recipientUserId").Value.ToString();
        var role = entry.Values.FirstOrDefault(v => v.Name == "role").Value.ToString();
        var title = entry.Values.FirstOrDefault(v => v.Name == "title").Value.ToString();
        var message = entry.Values.FirstOrDefault(v => v.Name == "message").Value.ToString();
        var actionUrl = entry.Values.FirstOrDefault(v => v.Name == "actionUrl").Value.ToString();
        var metadataJson = entry.Values.FirstOrDefault(v => v.Name == "metadataJson").Value.ToString();

        if (!Guid.TryParse(tradeIdStr, out var tradeId) || !Guid.TryParse(recipientUserIdStr, out var recipientUserId) || string.IsNullOrWhiteSpace(role))
        {
            await MoveToManualRecoveryAsync(db, entry, Guid.Empty, isAutoEnforced: false, 1, "INVALID_NOTIFICATION_OUTBOX_PAYLOAD", $"Outbox entry {entry.Id} thiếu thông tin người nhận.");
            await db.StreamAcknowledgeAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, entry.Id);
            return SealingJobOutcome.MovedToManualRecovery;
        }

        var sentKey = $"{NotificationSentKeyPrefix}{tradeId}:{role}";
        try
        {
            if (await db.KeyExistsAsync(sentKey))
            {
                await db.StreamAcknowledgeAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, entry.Id);
                return SealingJobOutcome.Succeeded;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PdfSigningWorker] Outbox không kiểm tra được cache Redis marker cho Trade {TradeId} ({Role}); tiếp tục qua khóa idempotency nguyên tử ở CSDL.", tradeId, role);
        }

        var retryKey = $"{NotificationRetryKeyPrefix}{entry.Id}";
        var idempotencyKey = BuildSealedNotificationIdempotencyKey(tradeId, recipientUserId);
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
            object? metadata = null;
            if (!string.IsNullOrWhiteSpace(metadataJson))
            {
                try { metadata = JsonSerializer.Deserialize<JsonElement>(metadataJson); } catch { }
            }

            await notificationService.TrySendIdempotentNotificationAsync(
                idempotencyKey,
                recipientUserId,
                NotificationType.CONTRACT_FULLY_SIGNED,
                title,
                message,
                actionUrl: actionUrl,
                referenceType: "TradeTransaction",
                referenceId: tradeId,
                metadata: metadata,
                sendEmail: true,
                cancellationToken: ct);

            try
            {
                await db.StringSetAsync(sentKey, DateTime.UtcNow.ToString("O"), TimeSpan.FromDays(30));
            }
            catch (Exception markEx)
            {
                _logger.LogWarning(markEx, "[PdfSigningWorker] Outbox đã xử lý thông báo cho Trade {TradeId} ({Role}) nhưng ghi cache Redis marker thất bại; khóa idempotency ở CSDL vẫn chống trùng.", tradeId, role);
            }

            try { await db.KeyDeleteAsync(retryKey); } catch { }
            await db.StreamAcknowledgeAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, entry.Id);
            return SealingJobOutcome.Succeeded;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            long attempts;
            try
            {
                attempts = await db.StringIncrementAsync(retryKey);
                await db.KeyExpireAsync(retryKey, TimeSpan.FromHours(24));
            }
            catch
            {
                return SealingJobOutcome.RetryPending;
            }

            if (attempts >= MaxTransientRetries)
            {
                await MoveToManualRecoveryAsync(db, entry, tradeId, isAutoEnforced: false, (int)attempts, "NOTIFICATION_RETRY_EXHAUSTED", $"Không thể gửi thông báo {role}: {ex.Message}");
                try { await db.KeyDeleteAsync(retryKey); } catch { }
                await db.StreamAcknowledgeAsync(NotificationOutboxStreamKey, NotificationOutboxGroupName, entry.Id);
                return SealingJobOutcome.MovedToManualRecovery;
            }

            return SealingJobOutcome.RetryPending;
        }
    }

    private static async Task<(byte[] RawPdfBytes, string? SmartCaSignedHash)> ResolveRawPdfBytesForSealingAsync(
        TradeTransaction trade,
        bool isAutoEnforced,
        IPdfContractService pdfContractService,
        ISmartCaSessionStore? sessionStore,
        ISmartCaSignatureVerifier? signatureVerifier,
        IUserMobileSigningService? mobileSigningService,
        CancellationToken ct)
    {
        if (isAutoEnforced)
        {
            return (await pdfContractService.GenerateRawPdfBytesAsync(trade.Id, isAutoEnforced: true, ct), null);
        }

        // Nhánh 1: Chữ ký số In-App SoftHSMv2 (SOFTHSM_MOBILE)
        var inAppSignatures = trade.TransferContract?.DigitalSignatures
            .Where(s => string.Equals(s.AuthMethod, "SOFTHSM_MOBILE", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? new List<DigitalSignature>();

        var inAppBuyer = inAppSignatures.FirstOrDefault(s => s.SignatureRole == SignatureRole.BUYER);
        var inAppSeller = inAppSignatures.FirstOrDefault(s => s.SignatureRole == SignatureRole.SELLER);

        if (inAppBuyer != null && inAppSeller != null)
        {
            if (mobileSigningService == null)
            {
                throw new ContractSealingPermanentException(
                    $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu dịch vụ xác minh chữ ký SoftHSM Mobile.");
            }

            var inAppParties = new[] { inAppBuyer, inAppSeller };
            var inAppEvidence = new List<(DigitalSignature Signature, string SignedHash, string HsmKeyLabel)>(2);

            foreach (var sig in inAppParties)
            {
                var signedHash = TryExtractAuditProperty(sig.AuditMetadataJson, "SignedDocumentHash")?.Trim().ToLowerInvariant();
                var hsmKeyLabel = TryExtractAuditProperty(sig.AuditMetadataJson, "HsmKeyLabel")?.Trim();

                if (string.IsNullOrWhiteSpace(signedHash) || signedHash.Length != 64)
                {
                    throw new ContractSealingPermanentException(
                        $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu SignedDocumentHash của {sig.SignatureRole}.");
                }

                if (string.IsNullOrWhiteSpace(hsmKeyLabel) || string.IsNullOrWhiteSpace(sig.CryptographicSignature))
                {
                    throw new ContractSealingPermanentException(
                        $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu HsmKeyLabel hoặc chữ ký mật mã của {sig.SignatureRole}.");
                }

                inAppEvidence.Add((sig, signedHash, hsmKeyLabel));
            }

            var inAppDistinctHashes = inAppEvidence.Select(e => e.SignedHash).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (inAppDistinctHashes.Count != 1)
            {
                throw new ContractSealingPermanentException(
                    $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: mã băm tài liệu giữa Bên Mua và Bên Bán không thống nhất.");
            }

            var expectedHash = inAppDistinctHashes[0];
            var inAppSnapshot = sessionStore != null ? await sessionStore.GetContractSnapshotAsync(trade.Id, ct) : null;
            var rawBytes = (inAppSnapshot != null && inAppSnapshot.RawPdfBytes.Length > 0)
                ? inAppSnapshot.RawPdfBytes
                : await pdfContractService.GenerateRawPdfBytesAsync(trade.Id, isAutoEnforced: false, ct);

            var actualHash = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new ContractSealingPermanentException(
                    $"Đối chiếu PDF niêm phong thất bại cho giao dịch {trade.TradeTransactionCode}: hash PDF ({actualHash}) không khớp hash đã ký ({expectedHash}).");
            }

            foreach (var (sig, signedHash, hsmKeyLabel) in inAppEvidence)
            {
                var isValid = await mobileSigningService.VerifyUserSignatureAsync(
                    hsmKeyLabel,
                    signedHash,
                    sig.CryptographicSignature!,
                    sig.PublicKey,
                    ct);

                if (!isValid)
                {
                    throw new ContractSealingPermanentException(
                        $"Tái xác minh chữ ký SoftHSM Mobile của {sig.SignatureRole} thất bại trước khi niêm phong.");
                }
            }

            return (rawBytes, expectedHash);
        }

        // Nhánh 2: VNPT SmartCA (giữ nguyên tương thích ngược)

        var smartCaSignatures = trade.TransferContract?.DigitalSignatures
            .Where(s => string.Equals(s.AuthMethod, "VNPT_SMARTCA", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? new List<DigitalSignature>();

        var buyerSignature = smartCaSignatures.FirstOrDefault(s => s.SignatureRole == SignatureRole.BUYER);
        var sellerSignature = smartCaSignatures.FirstOrDefault(s => s.SignatureRole == SignatureRole.SELLER);

        if (buyerSignature == null || sellerSignature == null)
        {
            throw new ContractSealingPermanentException(
                $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: bắt buộc phải có đủ bằng chứng chữ ký VNPT SmartCA của cả Bên Mua và Bên Bán.");
        }

        if (signatureVerifier == null)
        {
            throw new ContractSealingPermanentException(
                $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu bộ xác minh chữ ký VNPT SmartCA (ISmartCaSignatureVerifier).");
        }

        var requiredParties = new[] { buyerSignature, sellerSignature };
        var partyEvidence = new List<(DigitalSignature Signature, string SignedHash, string CertDataBase64, string SerialNumber)>(2);

        foreach (var sig in requiredParties)
        {
            var signedHash = TryExtractAuditProperty(sig.AuditMetadataJson, "SignedDocumentHash")?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(signedHash) || signedHash.Length != 64)
            {
                throw new ContractSealingPermanentException(
                    $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu hoặc sai định dạng SignedDocumentHash của {sig.SignatureRole}.");
            }

            var certDataBase64 = TryExtractAuditProperty(sig.AuditMetadataJson, "CertificateDataBase64");
            if (string.IsNullOrWhiteSpace(certDataBase64))
            {
                throw new ContractSealingPermanentException(
                    $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu chứng thư số X.509 (CertificateDataBase64) của {sig.SignatureRole}.");
            }

            var serialNumber = TryExtractAuditProperty(sig.AuditMetadataJson, "SerialNumber");
            if (string.IsNullOrWhiteSpace(serialNumber))
            {
                throw new ContractSealingPermanentException(
                    $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu số serial chứng thư (SerialNumber) của {sig.SignatureRole}.");
            }

            if (string.IsNullOrWhiteSpace(sig.CryptographicSignature))
            {
                throw new ContractSealingPermanentException(
                    $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: thiếu dữ liệu chữ ký mật mã SmartCA của {sig.SignatureRole}.");
            }

            partyEvidence.Add((sig, signedHash, certDataBase64, serialNumber));
        }

        var distinctHashes = partyEvidence
            .Select(e => e.SignedHash)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctHashes.Count != 1)
        {
            throw new ContractSealingPermanentException(
                $"Không thể niêm phong hợp đồng {trade.TradeTransactionCode}: mã băm tài liệu SmartCA giữa Bên Mua và Bên Bán không thống nhất.");
        }

        var expectedSignedHash = distinctHashes[0];

        if (sessionStore == null)
        {
            throw new InvalidOperationException(
                $"Kho phiên SmartCA chưa sẵn sàng để tải bản chụp PDF gốc cho giao dịch {trade.TradeTransactionCode}.");
        }

        // Lưu ý: nếu sessionStore (Redis) đang gián đoạn, ngoại lệ từ GetContractSnapshotAsync sẽ được xử lý như lỗi tạm thời để worker retry.
        var snapshot = await sessionStore.GetContractSnapshotAsync(trade.Id, ct);

        byte[] candidatePdfBytes;
        if (snapshot != null && snapshot.RawPdfBytes.Length > 0)
        {
            candidatePdfBytes = snapshot.RawPdfBytes;
        }
        else
        {
            candidatePdfBytes = await pdfContractService.GenerateRawPdfBytesAsync(trade.Id, isAutoEnforced: false, ct);
        }

        var actualRawHash = Convert.ToHexString(SHA256.HashData(candidatePdfBytes)).ToLowerInvariant();
        if (!string.Equals(actualRawHash, expectedSignedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new ContractSealingPermanentException(
                $"Đối chiếu PDF niêm phong thất bại cho giao dịch {trade.TradeTransactionCode}: hash PDF cần niêm phong ({actualRawHash}) không khớp hash đã ký SmartCA ({expectedSignedHash}).");
        }

        // Bắt buộc tái xác minh mật mã chữ ký SmartCA của cả Bên Mua và Bên Bán trước khi niêm phong PDF
        foreach (var (sig, signedHash, certDataBase64, serialNumber) in partyEvidence)
        {
            var check = signatureVerifier.Verify(
                sig.CryptographicSignature!,
                signedHash,
                certDataBase64,
                serialNumber,
                sig.SignedAt);

            if (!check.IsValid)
            {
                throw new ContractSealingPermanentException(
                    $"Tái xác minh chữ ký SmartCA của {sig.SignatureRole} thất bại trước khi niêm phong: {check.ErrorMessage}");
            }
        }

        return (candidatePdfBytes, expectedSignedHash);
    }

    private static string? TryExtractAuditProperty(string? auditMetadataJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(auditMetadataJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(auditMetadataJson);
            if (doc.RootElement.TryGetProperty(propertyName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
            // Bỏ qua metadata không phải JSON
        }

        return null;
    }
}
