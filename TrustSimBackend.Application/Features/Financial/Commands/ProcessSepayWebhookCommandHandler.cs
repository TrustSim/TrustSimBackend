using MediatR;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Financial.Commands;

/// <summary>
/// Xử lý Webhook tự động từ SePay: xác thực Token, đối soát mã giao dịch, kiểm tra Idempotency
/// và ghi nhận dòng tiền qua Sổ cái Ghi kép (Double-Entry Ledger) có gắn mã băm Hash Chain SHA-256,
/// đồng thời đồng bộ số dư khả dụng lên Redis Hot Cache và gửi thông báo cho người dùng.
/// </summary>
public class ProcessSepayWebhookCommandHandler : IRequestHandler<ProcessSepayWebhookCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISePayService _sePayService;
    private readonly ILedgerService _ledgerService;
    private readonly IRedisAuctionCacheService _redisCache;
    private readonly INotificationService _notificationService;
    private readonly ILogger<ProcessSepayWebhookCommandHandler> _logger;

    public ProcessSepayWebhookCommandHandler(
        IUnitOfWork unitOfWork,
        ISePayService sePayService,
        ILedgerService ledgerService,
        IRedisAuctionCacheService redisCache,
        INotificationService notificationService,
        ILogger<ProcessSepayWebhookCommandHandler> logger)
    {
        _unitOfWork = unitOfWork;
        _sePayService = sePayService;
        _ledgerService = ledgerService;
        _redisCache = redisCache;
        _notificationService = notificationService;
        _logger = logger;
    }

    public async Task<bool> Handle(ProcessSepayWebhookCommand request, CancellationToken cancellationToken)
    {
        var payload = request.WebhookPayload;

        _logger.LogInformation(
            "[SePay Webhook] Nhận Webhook giao dịch ID={Id}, Ngân hàng={Gateway}, Số tiền={Amount}, Nội dung='{Content}', Code='{Code}'",
            payload.Id, payload.Gateway, payload.TransferAmount, payload.Content, payload.Code);

        // 1. Xác thực Webhook Token / API Key
        if (!_sePayService.ValidateWebhookToken(request.AuthorizationHeader))
        {
            _logger.LogWarning("[SePay Webhook] Xác thực token thất bại.");
            throw new UnauthorizedException("Mã xác thực Webhook SePay không hợp lệ.");
        }

        // 2. Chỉ xử lý tiền vào ("in")
        if (!string.IsNullOrWhiteSpace(payload.TransferType) && !string.Equals(payload.TransferType, "in", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("[SePay Webhook] Bỏ qua giao dịch không phải tiền vào (TransferType={Type}).", payload.TransferType);
            return true;
        }

        // 3. Trích xuất mã giao dịch TS...
        var transactionCode = (!string.IsNullOrWhiteSpace(payload.Content) ? _sePayService.ExtractTransactionCode(payload.Content) : null)
            ?? (!string.IsNullOrWhiteSpace(payload.Code) ? _sePayService.ExtractTransactionCode(payload.Code) ?? payload.Code.Trim() : null);

        if (string.IsNullOrWhiteSpace(transactionCode))
        {
            _logger.LogWarning("[SePay Webhook] Không tìm thấy mã giao dịch hợp lệ trong nội dung '{Content}' hoặc Code '{Code}'.", payload.Content, payload.Code);
            return true;
        }

        // 4. Tìm giao dịch trong Database (trước khi lấy khóa)
        var initialTransaction = await _unitOfWork.WalletTransactions.GetByTransactionCodeAsync(transactionCode, cancellationToken);
        if (initialTransaction == null && !string.IsNullOrWhiteSpace(payload.Code))
        {
            initialTransaction = await _unitOfWork.WalletTransactions.GetByTransactionCodeAsync(payload.Code.Trim(), cancellationToken);
        }

        if (initialTransaction == null)
        {
            _logger.LogWarning("[SePay Webhook] Không tìm thấy WalletTransaction với mã '{Code}' trong cơ sở dữ liệu.", transactionCode);
            return true;
        }

        // 5. Kiểm tra số tiền nhận
        if (payload.TransferAmount <= 0)
        {
            _logger.LogWarning("[SePay Webhook] Số tiền nhận không hợp lệ ({Amount} VNĐ) cho mã '{Code}'.", payload.TransferAmount, transactionCode);
            return false;
        }

        var amountToCredit = payload.TransferAmount;
        var externalId = payload.Id.ToString();
        var idempotencyKey = $"SEPAY-{payload.Id}";
        var transactionId = initialTransaction.Id;
        var walletId = initialTransaction.WalletId;

        Guid? userAccountId = null;
        decimal updatedAvailableBalance = 0m;
        decimal updatedLockedBalance = 0m;
        string? committedJournalCode = null;
        var committed = false;

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var _ = await _unitOfWork.WalletTransactions.AcquireWebhookLockAsync(transactionId, walletId, cancellationToken);

            // Tải lại trạng thái mới nhất bên trong lock để chống double-credit / race 500
            _unitOfWork.ClearChangeTracker();

            var transaction = await _unitOfWork.WalletTransactions.GetByIdAsync(transactionId, cancellationToken);
            if (transaction == null)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                return true;
            }

            var existingJournal = await _unitOfWork.LedgerJournals.GetByIdempotencyKeyAsync(idempotencyKey, cancellationToken);
            if (transaction.TransactionStatus == TransactionStatus.COMPLETED || existingJournal != null)
            {
                _logger.LogInformation(
                    "[SePay Webhook] Giao dịch '{Code}' (IdempotencyKey={Key}) đã hoàn tất trước đó. Trả về idempotent 200.",
                    transaction.TransactionCode, idempotencyKey);
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                return true;
            }

            var wallet = transaction.Wallet ?? await _unitOfWork.Wallets.GetByIdAsync(transaction.WalletId, cancellationToken);
            if (wallet == null)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                _logger.LogError("[SePay Webhook] Không tìm thấy Wallet với ID '{WalletId}'.", transaction.WalletId);
                throw new NotFoundException($"Không tìm thấy ví tiền với ID '{transaction.WalletId}'.");
            }

            if (wallet.WalletStatus == WalletStatus.LOCKED)
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                _logger.LogWarning(
                    "[SePay Webhook] Ví '{WalletId}' đang bị LOCKED (Lý do: {Reason}). Từ chối cộng tiền tự động cho GD '{TxCode}' (SePayId={ExternalId}, Amount={Amount:N0} VNĐ) để chờ đối soát an toàn.",
                    wallet.Id, wallet.FrozenReason ?? "N/A", transaction.TransactionCode, externalId, amountToCredit);
                throw new BadRequestException(wallet.BuildFriendlyLockedMessage());
            }

            transaction.Amount = amountToCredit;
            transaction.BalanceBefore = wallet.AvailableBalance;

            // 8. Ghi sổ cái kép bất biến (Nợ 1010 / Có 2010), nối chuỗi SHA-256 Hash Chain & ký số ECDsa
            var journal = await _ledgerService.PostDepositAsync(
                wallet.Id,
                amountToCredit,
                transaction.TransactionCode,
                externalId,
                idempotencyKey,
                cancellationToken);

            transaction.BalanceAfter = wallet.AvailableBalance;
            transaction.TransactionStatus = TransactionStatus.COMPLETED;
            transaction.CompletedAt = DateTime.UtcNow;
            transaction.ExternalTransactionId = externalId;
            transaction.Description = $"Nạp tiền thành công qua SePay ({payload.Gateway} - GD #{payload.Id}) - Chứng từ #{journal.JournalCode}";

            _unitOfWork.WalletTransactions.Update(transaction);

            // 9. Cập nhật PaymentIntent nếu có
            var paymentIntent = await _unitOfWork.PaymentIntents.GetByCodeAsync($"PI-{transaction.TransactionCode}", cancellationToken);
            if (paymentIntent != null && paymentIntent.Status != PaymentIntentStatus.SUCCEEDED)
            {
                paymentIntent.Status = PaymentIntentStatus.SUCCEEDED;
                paymentIntent.ExternalTransactionId = externalId;
                paymentIntent.SucceededAt = DateTime.UtcNow;
                _unitOfWork.PaymentIntents.Update(paymentIntent);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);

            userAccountId = wallet.UserAccountId;
            updatedAvailableBalance = wallet.AvailableBalance;
            updatedLockedBalance = wallet.LockedBalance;
            committedJournalCode = journal.JournalCode;
            committed = true;
        }
        catch (Exception ex) when (ex is not NotFoundException and not BadRequestException and not UnauthorizedException and not OperationCanceledException)
        {
            try
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            }
            catch
            {
                // Ignore rollback failure after failed commit
            }

            _unitOfWork.ClearChangeTracker();
            var alreadyCompletedTx = await _unitOfWork.WalletTransactions.GetByIdAsync(transactionId, cancellationToken);
            var alreadyPostedJournal = await _unitOfWork.LedgerJournals.GetByIdempotencyKeyAsync(idempotencyKey, cancellationToken);
            if (alreadyCompletedTx?.TransactionStatus == TransactionStatus.COMPLETED || alreadyPostedJournal != null)
            {
                _logger.LogInformation(
                    ex,
                    "[SePay Webhook] Bắt được race condition trên webhook trùng (IdempotencyKey={Key}), giao dịch đã được commit bởi request song song.",
                    idempotencyKey);
                return true;
            }

            throw;
        }

        if (!committed || !userAccountId.HasValue)
        {
            return true;
        }

        // 10. Đồng bộ số dư mới lên Redis Cache Hot State (sau commit)
        try
        {
            await _redisCache.SyncWalletBalanceAsync(userAccountId.Value, updatedAvailableBalance, updatedLockedBalance, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[SePay Webhook] Không thể đồng bộ Redis cho ví '{WalletId}' sau khi đã commit nạp tiền.", walletId);
        }

        // 11. Bắn thông báo nạp tiền thành công (sau commit)
        try
        {
            await _notificationService.SendNotificationAsync(
                userId: userAccountId.Value,
                type: NotificationType.WALLET_TOPUP_SUCCESS,
                title: $"💵 Nạp tiền thành công +{amountToCredit:N0} VNĐ",
                content: $"Bạn vừa nạp thành công {amountToCredit:N0} VNĐ vào ví TrustSim qua {payload.Gateway}. Số dư khả dụng hiện tại: {updatedAvailableBalance:N0} VNĐ.",
                referenceType: "WalletTransaction",
                referenceId: transactionId,
                sendEmail: false,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[SePay Webhook] Không thể gửi thông báo nạp tiền cho ví '{WalletId}' sau khi đã commit.", walletId);
        }

        _logger.LogInformation(
            "[SePay Webhook] Nạp tiền THÀNH CÔNG cho ví '{WalletId}'. Số tiền: {Amount:N0} VNĐ. Số dư mới: {NewBalance:N0} VNĐ. Chứng từ sổ cái: '{JournalCode}'.",
            walletId, amountToCredit, updatedAvailableBalance, committedJournalCode);

        return true;
    }
}
