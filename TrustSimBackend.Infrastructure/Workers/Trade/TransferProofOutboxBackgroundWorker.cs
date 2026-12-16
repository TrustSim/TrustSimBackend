using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Workers.Trade;

public interface ITransferProofOutboxProcessor
{
    Task<int> ProcessNextBatchAsync(string workerId, int batchSize = 10, CancellationToken cancellationToken = default);
}

/// <summary>
/// Consumer bền vững xử lý các durable outbox message hậu-commit của luồng duyệt/rút/hoàn tất TransferProof:
/// - Thuê nguyên tử (atomic lease / FOR UPDATE SKIP LOCKED) để nhiều worker đồng thời không chạy trùng cùng message.
/// - Mọi handler (cancel delay job, niêm phong PDF thanh lý, notification) đều idempotent.
/// - Retry với backoff khi lỗi tạm thời và chuyển MANUAL_RECOVERY_REQUIRED khi vượt ngưỡng maxAttempts.
/// </summary>
public sealed class TransferProofOutboxProcessor : ITransferProofOutboxProcessor
{
    public const int DefaultMaxAttempts = 5;

    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly IPdfContractService _pdfContractService;
    private readonly IPdfSigningService _pdfSigningService;
    private readonly ICloudStorageService _cloudStorageService;
    private readonly INotificationService _notificationService;
    private readonly ISystemClock _clock;
    private readonly ILogger<TransferProofOutboxProcessor> _logger;
    private readonly WorkerScheduleSettings _schedules;

    public TransferProofOutboxProcessor(
        IUnitOfWork unitOfWork,
        IAuctionDelayQueueService delayQueue,
        IPdfContractService pdfContractService,
        IPdfSigningService pdfSigningService,
        ICloudStorageService cloudStorageService,
        INotificationService notificationService,
        ISystemClock clock,
        ILogger<TransferProofOutboxProcessor> logger,
        IOptions<WorkerScheduleSettings> scheduleOptions)
    {
        _unitOfWork = unitOfWork;
        _delayQueue = delayQueue;
        _pdfContractService = pdfContractService;
        _pdfSigningService = pdfSigningService;
        _cloudStorageService = cloudStorageService;
        _notificationService = notificationService;
        _clock = clock;
        _logger = logger;
        _schedules = scheduleOptions.Value;
    }

    public async Task<int> ProcessNextBatchAsync(
        string workerId,
        int batchSize = 10,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = _clock.UtcNow;
        var batch = await _unitOfWork.TransferProofReviews.ClaimOutboxBatchAsync(
            workerId,
            nowUtc,
            TimeSpan.FromMinutes(_schedules.TransferProofOutboxLeaseMinutes),
            batchSize,
            cancellationToken);

        if (batch.Count == 0)
        {
            return 0;
        }

        foreach (var message in batch)
        {
            try
            {
                await DispatchMessageAsync(message, cancellationToken);
                await _unitOfWork.TransferProofReviews.MarkOutboxProcessedAsync(message.Id, _clock.UtcNow, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var nextBackoff = TimeSpan.FromSeconds(Math.Min(_schedules.TransferProofOutboxMaxBackoffSeconds, 5 * Math.Pow(2, message.Attempts)));
                _logger.LogWarning(
                    ex,
                    "[TransferProofOutbox] Xử lý thất bại message {MessageId} ({MessageType}, attempt {Attempt}/{Max}). Lập lịch retry hoặc chuyển manual recovery.",
                    message.Id, message.MessageType, message.Attempts + 1, DefaultMaxAttempts);

                await _unitOfWork.TransferProofReviews.MarkOutboxFailedAsync(
                    message.Id,
                    ex.Message,
                    _clock.UtcNow,
                    DefaultMaxAttempts,
                    nextBackoff,
                    cancellationToken);
            }
        }

        return batch.Count;
    }

    private async Task DispatchMessageAsync(TransferProofOutboxMessage message, CancellationToken ct)
    {
        switch (message.MessageType)
        {
            case "TRADE_COMPLETE_POST_COMMIT":
                await HandleTradeCompletePostCommitAsync(message, ct);
                break;
            case "PROOF_REVIEW_NOTIFICATION":
                await HandleProofReviewNotificationAsync(message, ct);
                break;
            case "PROOF_WITHDRAWN_POST_COMMIT":
                await HandleProofWithdrawnPostCommitAsync(message, ct);
                break;
            default:
                throw new InvalidOperationException($"MessageType outbox không được hỗ trợ: '{message.MessageType}'.");
        }
    }

    private async Task HandleTradeCompletePostCommitAsync(TransferProofOutboxMessage message, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(message.PayloadJson);
        var root = doc.RootElement;
        var escrowAmount = root.TryGetProperty("escrowAmount", out var e) ? e.GetDecimal() : 0m;
        var platformFeeAmount = root.TryGetProperty("platformFeeAmount", out var f) ? f.GetDecimal() : 0m;
        var netSellerPayout = root.TryGetProperty("netSellerPayout", out var n) ? n.GetDecimal() : 0m;

        var trade = await _unitOfWork.TradeTransactions.GetByIdAsync(message.TradeId, ct);
        if (trade == null)
        {
            return;
        }

        // 1. Hủy delay job LIQUIDATION_DEADLINE (idempotent)
        await _delayQueue.CancelJobAsync(trade.AuctionId, AuctionDelayJobTypes.LIQUIDATION_DEADLINE, ct);

        // 2. Niêm phong & upload Văn bản số 3 (idempotent: bỏ qua nếu đã có LiquidationDocumentUrl)
        if (trade.TransferContract != null && string.IsNullOrWhiteSpace(trade.TransferContract.LiquidationDocumentUrl))
        {
            var rawLiqBytes = await _pdfContractService.GenerateLiquidationMinutePdfAsync(trade.Id, ct);
            var isAuto = trade.TransferContract.IsAutoEnforced;
            var stampBoxes = await _pdfContractService.GetStampBoxesAsync(trade.Id, isAuto, ct);

            var signResult = await _pdfSigningService.SignPdfPadesAsync(
                rawLiqBytes,
                "Nghiệm thu hoàn tất chuyển quyền sử dụng SIM và thanh lý giao dịch điện tử",
                "Hà Nội, Việt Nam",
                stampBoxes,
                ct);

            var simPhone = trade.SimNumber?.PhoneNumber?.Replace("+", "") ?? "SIM";
            var liqFileName = $"BienBanThanhLy_{trade.TradeTransactionCode}_{simPhone}_Signed.pdf";
            var liqUrl = await _cloudStorageService.UploadImageBytesAsync(
                signResult.SignedPdfBytes,
                liqFileName,
                "contracts",
                "application/pdf",
                ct);

            trade.TransferContract.LiquidationDocumentUrl = liqUrl;
            trade.TransferContract.LiquidationDocumentHash = signResult.Sha256Hash;
            trade.TransferContract.LiquidationSealedAt = signResult.SignedAt;
            await _unitOfWork.SaveChangesAsync(ct);
        }

        // Dispute settlement has a separate durable notification with the adjudicated outcome and actual credit.
        if (root.TryGetProperty("source", out var source) && source.GetString() == "DISPUTE_SETTLEMENT") return;

        // 3. Gửi thông báo hoàn tất idempotent (atomic DB key chống gửi trùng khi retry)
        var liqPdfUrl = trade.TransferContract?.LiquidationDocumentUrl;
        var completionMetadata = new
        {
            tradeId = trade.Id,
            tradeCode = trade.TradeTransactionCode,
            auctionId = trade.AuctionId,
            simNumber = trade.SimNumber?.PhoneNumber,
            escrowAmount,
            platformFeeAmount,
            netSellerPayout,
            liquidationDocumentUrl = liqPdfUrl,
            isAutoLiquidated = false,
            stage = "COMPLETED_ADMIN_REVIEW"
        };

        await _notificationService.TrySendIdempotentNotificationAsync(
            idempotencyKey: $"OUTBOX:TRADE_COMPLETE:SELLER:{trade.Id:N}",
            userId: trade.SellerId,
            type: NotificationType.ESCROW_RELEASED_SELLER_PAYOUT,
            title: "Giao dịch bán SIM thành công - Tiền đã về ví!",
            content: $"Ban Quản Trị đã duyệt hồ sơ nghiệm thu SIM {trade.SimNumber?.PhoneNumber}. Bạn nhận được {netSellerPayout:N0} VNĐ vào ví (sau khi trừ phí sàn). Biên bản nghiệm thu và thanh lý đã được niêm phong chữ ký số PAdES X.509.",
            actionUrl: liqPdfUrl ?? $"/trade/{trade.Id}",
            referenceType: "TradeTransaction",
            referenceId: trade.Id,
            metadata: completionMetadata,
            sendEmail: true,
            cancellationToken: ct);

        await _notificationService.TrySendIdempotentNotificationAsync(
            idempotencyKey: $"OUTBOX:TRADE_COMPLETE:BUYER:{trade.Id:N}",
            userId: trade.BuyerId,
            type: NotificationType.TRADE_COMPLETED_LIQUIDATED,
            title: "Chúc mừng bạn đã sở hữu SIM chính chủ!",
            content: $"Ban Quản Trị đã duyệt hoàn tất chuyển nhượng SIM {trade.SimNumber?.PhoneNumber}. Bạn đã trở thành chủ sở hữu chính thức. Biên bản nghiệm thu và thanh lý đã được niêm phong chữ ký số PAdES X.509.",
            actionUrl: liqPdfUrl ?? $"/trade/{trade.Id}",
            referenceType: "TradeTransaction",
            referenceId: trade.Id,
            metadata: completionMetadata,
            sendEmail: true,
            cancellationToken: ct);
    }

    private async Task HandleProofReviewNotificationAsync(TransferProofOutboxMessage message, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(message.PayloadJson);
        var root = doc.RootElement;
        var proofId = root.GetProperty("proofId").GetGuid();
        var isTargetSeller = root.GetProperty("isTargetSeller").GetBoolean();
        var isApproved = root.GetProperty("isApproved").GetBoolean();
        var rejectionReason = root.TryGetProperty("rejectionReason", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString()
            : null;

        var trade = await _unitOfWork.TradeTransactions.GetByIdAsync(message.TradeId, ct);
        if (trade == null)
        {
            return;
        }

        var phone = trade.SimNumber?.PhoneNumber;
        if (isApproved && isTargetSeller)
        {
            var metadata = new
            {
                tradeId = trade.Id,
                tradeCode = trade.TradeTransactionCode,
                auctionId = trade.AuctionId,
                simNumber = phone,
                proofId,
                proofType = TransferProofType.SELLER_HANDOVER.ToString(),
                liquidationDeadline = trade.LiquidationDeadline,
                stage = "SELLER_PROOF_APPROVED"
            };

            await _notificationService.TrySendIdempotentNotificationAsync(
                idempotencyKey: $"OUTBOX:PROOF_APPROVED:BUYER:{proofId:N}",
                userId: trade.BuyerId,
                type: NotificationType.TRANSFER_PROOF_APPROVED,
                title: "Biên bản sang tên SIM đã được duyệt - Mời nghiệm thu!",
                content: $"Hồ sơ sang tên của Bên Bán cho SIM {phone} (Mã GD: {trade.TradeTransactionCode}) đã được Ban Quản Trị duyệt hợp lệ. Vui lòng lắp SIM kiểm tra sóng và tải ảnh nghiệm thu lên hệ thống.",
                actionUrl: $"/trade/{trade.Id}",
                referenceType: "TradeTransaction",
                referenceId: trade.Id,
                metadata: metadata,
                sendEmail: true,
                cancellationToken: ct);

            await _notificationService.TrySendIdempotentNotificationAsync(
                idempotencyKey: $"OUTBOX:PROOF_APPROVED:SELLER:{proofId:N}",
                userId: trade.SellerId,
                type: NotificationType.TRANSFER_PROOF_APPROVED,
                title: "Biên bản sang tên SIM đã được phê duyệt",
                content: $"Biên bản sang tên cho SIM {phone} (Mã GD: {trade.TradeTransactionCode}) đã được Ban Quản Trị duyệt thành công. Hệ thống đang yêu cầu Bên Mua nghiệm thu SIM.",
                actionUrl: $"/trade/{trade.Id}",
                referenceType: "TradeTransaction",
                referenceId: trade.Id,
                metadata: metadata,
                sendEmail: false,
                cancellationToken: ct);
            return;
        }

        if (!isApproved)
        {
            var recipientId = isTargetSeller ? trade.SellerId : trade.BuyerId;
            var reasonText = string.IsNullOrWhiteSpace(rejectionReason) ? "Hồ sơ không hợp lệ" : rejectionReason.Trim();
            var metadata = new
            {
                tradeId = trade.Id,
                tradeCode = trade.TradeTransactionCode,
                auctionId = trade.AuctionId,
                simNumber = phone,
                proofId,
                proofType = (isTargetSeller ? TransferProofType.SELLER_HANDOVER : TransferProofType.BUYER_RECEIPT).ToString(),
                rejectionReason = reasonText,
                stage = isTargetSeller ? "SELLER_PROOF_REJECTED" : "BUYER_PROOF_REJECTED"
            };

            await _notificationService.TrySendIdempotentNotificationAsync(
                idempotencyKey: $"OUTBOX:PROOF_REJECTED:{proofId:N}",
                userId: recipientId,
                type: NotificationType.TRANSFER_PROOF_REJECTED,
                title: isTargetSeller ? "Biên bản sang tên SIM bị từ chối" : "Ảnh nghiệm thu SIM bị từ chối",
                content: isTargetSeller
                    ? $"Hồ sơ sang tên cho SIM {phone} (Mã GD: {trade.TradeTransactionCode}) bị Ban Quản Trị từ chối với lý do: {reasonText}. Vui lòng nộp lại bộ bằng chứng chính xác trước hạn."
                    : $"Ảnh nghiệm thu SIM {phone} (Mã GD: {trade.TradeTransactionCode}) bị Ban Quản Trị từ chối với lý do: {reasonText}. Vui lòng tải lại ảnh kiểm tra sóng / app nhà mạng.",
                actionUrl: $"/trade/{trade.Id}",
                referenceType: "TradeTransaction",
                referenceId: trade.Id,
                metadata: metadata,
                sendEmail: true,
                cancellationToken: ct);
        }
    }

    private async Task HandleProofWithdrawnPostCommitAsync(TransferProofOutboxMessage message, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(message.PayloadJson);
        var root = doc.RootElement;
        var proofId = root.GetProperty("proofId").GetGuid();
        var isSellerProof = root.GetProperty("isSellerProof").GetBoolean();

        var trade = await _unitOfWork.TradeTransactions.GetByIdAsync(message.TradeId, ct);
        if (trade == null)
        {
            return;
        }

        if (isSellerProof)
        {
            await _delayQueue.CancelJobAsync(trade.AuctionId, AuctionDelayJobTypes.LIQUIDATION_DEADLINE, ct);
        }

        var counterpartyId = isSellerProof ? trade.BuyerId : trade.SellerId;
        var actorId = isSellerProof ? trade.SellerId : trade.BuyerId;
        var phone = trade.SimNumber?.PhoneNumber;
        var metadata = new
        {
            tradeId = trade.Id,
            tradeCode = trade.TradeTransactionCode,
            auctionId = trade.AuctionId,
            simNumber = phone,
            proofId,
            proofType = (isSellerProof ? TransferProofType.SELLER_HANDOVER : TransferProofType.BUYER_RECEIPT).ToString(),
            stage = isSellerProof ? "SELLER_PROOF_WITHDRAWN" : "BUYER_PROOF_WITHDRAWN"
        };

        await _notificationService.TrySendIdempotentNotificationAsync(
            idempotencyKey: $"OUTBOX:PROOF_WITHDRAWN:COUNTERPARTY:{proofId:N}",
            userId: counterpartyId,
            type: NotificationType.TRANSFER_PROOF_WITHDRAWN,
            title: isSellerProof ? "Người bán đã thu hồi biên bản sang tên SIM" : "Người mua đã thu hồi ảnh nghiệm thu SIM",
            content: isSellerProof
                ? $"Người bán đã thu hồi bộ bằng chứng sang tên đang chờ duyệt cho SIM {phone} (Mã GD: {trade.TradeTransactionCode}) để cập nhật lại hồ sơ."
                : $"Người mua đã thu hồi bộ ảnh nghiệm thu đang chờ duyệt cho SIM {phone} (Mã GD: {trade.TradeTransactionCode}) để tải lại ảnh mới.",
            actionUrl: $"/trade/{trade.Id}",
            referenceType: "TradeTransaction",
            referenceId: trade.Id,
            metadata: metadata,
            sendEmail: false,
            cancellationToken: ct);

        await _notificationService.SendNotificationToRolesAsync(
            new[] { UserRole.ADMIN, UserRole.CONSULTANT },
            NotificationType.TRANSFER_PROOF_WITHDRAWN,
            "Bộ bằng chứng chờ duyệt đã được thu hồi",
            $"{(isSellerProof ? "Người bán" : "Người mua")} đã thu hồi bộ bằng chứng chờ duyệt của SIM {phone} (Mã GD: {trade.TradeTransactionCode}).",
            actionUrl: $"/transfer-review?tradeId={trade.Id}",
            referenceType: "TradeTransaction",
            referenceId: trade.Id,
            metadata: metadata,
            sendEmail: false,
            excludeUserId: actorId,
            cancellationToken: ct);
    }
}

/// <summary>
/// BackgroundService tiêu thụ durable outbox cho vòng đời duyệt/rút/hoàn tất TransferProof.
/// </summary>
public sealed class TransferProofOutboxBackgroundWorker : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<TransferProofOutboxBackgroundWorker> _logger;
    private readonly string _workerId = $"proof-outbox-{Environment.MachineName}-{Guid.NewGuid():N}"[..Math.Min(64, 30 + Environment.MachineName.Length)];

    public TransferProofOutboxBackgroundWorker(
        IServiceProvider serviceProvider,
        ILogger<TransferProofOutboxBackgroundWorker> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[TransferProofOutboxWorker] Khởi động worker '{WorkerId}'.", _workerId);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<ITransferProofOutboxProcessor>();
                var processed = await processor.ProcessNextBatchAsync(_workerId, batchSize: 10, stoppingToken);

                await Task.Delay(processed > 0 ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[TransferProofOutboxWorker] Lỗi vòng lặp tiêu thụ durable outbox.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
