using System.Text.Json;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Helpers;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Commands;

/// <summary>
/// Handler xử lý thu hồi (hủy) bộ bằng chứng đang PENDING để người dùng có thể tải lên bộ bằng chứng thay thế.
/// Bảo vệ cạnh tranh bằng parent lock + CAS version và chỉ hủy delay job / gửi thông báo sau commit.
/// </summary>
public class WithdrawTransferProofCommandHandler : IRequestHandler<WithdrawTransferProofCommand, SimTransferDetailsDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly INotificationService? _notificationService;
    private readonly ILogger<WithdrawTransferProofCommandHandler> _logger;
    private readonly TransferProofReviewSettings? _settings;
    private readonly PlatformFeeSettings _feeSettings;
    private readonly ISystemClock? _clock;

    public WithdrawTransferProofCommandHandler(
        IUnitOfWork unitOfWork,
        IAuctionDelayQueueService delayQueue,
        ILogger<WithdrawTransferProofCommandHandler> logger,
        IOptions<PlatformFeeSettings> feeOptions,
        INotificationService? notificationService = null,
        IOptions<TransferProofReviewSettings>? settings = null,
        ISystemClock? clock = null)
    {
        _unitOfWork = unitOfWork;
        _delayQueue = delayQueue;
        _logger = logger;
        _feeSettings = feeOptions.Value;
        _notificationService = notificationService;
        _settings = settings?.Value;
        _clock = clock;
    }

    public async Task<SimTransferDetailsDto> Handle(WithdrawTransferProofCommand request, CancellationToken cancellationToken)
    {
        var strictByConfig = _settings?.EnforceStrictVersionAndAssignment ?? false;
        var normalizedExpectedVersion = !strictByConfig && request.ExpectedVersion == 0
            ? (int?)null
            : request.ExpectedVersion;
        var enforceStrict = normalizedExpectedVersion.HasValue || strictByConfig;
        var now = _clock?.UtcNow ?? DateTime.UtcNow;

        if (enforceStrict)
        {
            if (!normalizedExpectedVersion.HasValue || normalizedExpectedVersion.Value < 1)
            {
                throw new BadRequestException("Thiếu hoặc sai phiên bản hồ sơ (expectedVersion bắt buộc phải >= 1).");
            }

            if (!string.IsNullOrWhiteSpace(request.Reason) && request.Reason.Trim().Length > 500)
            {
                throw new BadRequestException("Lý do thu hồi hồ sơ không được vượt quá 500 ký tự.");
            }
        }

        var initialProof = await _unitOfWork.TradeTransactions.GetTransferProofByIdAsync(request.TransferProofId, cancellationToken);
        if (initialProof == null)
        {
            throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{request.TransferProofId}'.");
        }

        var initialTrade = await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(initialProof.AuctionId, cancellationToken);
        if (initialTrade == null)
        {
            throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng cho phiên đấu giá '{initialProof.AuctionId}'.");
        }

        // Xác thực chủ thể rút TRƯỚC khi reload/serialize bất kỳ conflict snapshot nào
        var isAuthorizedSubmitter = initialProof.SubmittedByUserId == request.UserId
            || (initialProof.ProofType == TransferProofType.SELLER_HANDOVER && initialTrade.SellerId == request.UserId)
            || (initialProof.ProofType == TransferProofType.BUYER_RECEIPT && initialTrade.BuyerId == request.UserId);

        if (!isAuthorizedSubmitter)
        {
            throw new ForbiddenAccessException("Bạn không có quyền thu hồi bộ bằng chứng này.");
        }

        var isSellerProof = initialProof.ProofType == TransferProofType.SELLER_HANDOVER;

        if (enforceStrict)
        {
            var actor = _unitOfWork.Users != null
                ? await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
                : null;
            var actorName = TransferProofReviewStateMapper.ResolveDisplayName(actor, request.UserId);
            var auctionId = initialProof.AuctionId;
            var tradeId = initialTrade.Id;
            var proofId = initialProof.Id;

            await _unitOfWork.BeginTransactionAsync(cancellationToken);
            try
            {
                // 1. Lấy khóa parent TRƯỚC khi đọc/ra quyết định
                await _unitOfWork.TransferProofReviews.TryAcquireTradeLockAsync(tradeId, cancellationToken);

                // 2. Xóa stale tracking và tải lại graph MỚI NHẤT bên trong transaction đã khóa
                _unitOfWork.ClearChangeTracker();
                var lockedTrade = await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(auctionId, cancellationToken)
                    ?? throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng cho phiên đấu giá '{auctionId}'.");
                var freshProof = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(proofId, cancellationToken)
                    ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{proofId}'.");

                if (lockedTrade.SimTransfer == null)
                {
                    await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                    throw new BadRequestException("Tiến trình bàn giao SIM chưa được khởi tạo cho giao dịch này.");
                }

                // 3. Revalidate trạng thái terminal/stale SAU khóa -> trả 409 với snapshot REDACTED (không trả 400!)
                if (lockedTrade.SimTransfer.SimTransferStatus == SimTransferStatus.COMPLETED
                    || lockedTrade.SimTransfer.SimTransferStatus == SimTransferStatus.CANCELLED
                    || freshProof.ProofStatus != ProofStatus.PENDING
                    || freshProof.Version != request.ExpectedVersion!.Value)
                {
                    await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                    _unitOfWork.ClearChangeTracker();
                    var redactedLatest = TransferProofReviewStateMapper.MapToRedactedWithdrawConflictDto(freshProof, _clock?.UtcNow ?? DateTime.UtcNow);
                    throw new TransferProofStateConflictException(
                        "Trạng thái hoặc phiên bản bộ bằng chứng đã thay đổi, không thể thu hồi.",
                        redactedLatest);
                }

                var casResult = await _unitOfWork.TransferProofReviews.TryWithdrawAsync(
                    proofId,
                    request.ExpectedVersion!.Value,
                    request.UserId,
                    actorName,
                    request.Reason,
                    now,
                    cancellationToken);

                if (!casResult.Succeeded)
                {
                    await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                    _unitOfWork.ClearChangeTracker();

                    var latestAfterFail = await _unitOfWork.TransferProofReviews.GetProofFreshNoTrackingAsync(proofId, cancellationToken)
                        ?? throw new NotFoundException($"Không tìm thấy bộ bằng chứng có ID '{proofId}'.");

                    var redactedLatest = TransferProofReviewStateMapper.MapToRedactedWithdrawConflictDto(latestAfterFail, _clock?.UtcNow ?? DateTime.UtcNow);
                    throw new TransferProofStateConflictException(
                        "Trạng thái hoặc phiên bản bộ bằng chứng đã thay đổi, không thể thu hồi.",
                        redactedLatest);
                }

                if (isSellerProof)
                {
                    lockedTrade.SimTransfer.SimTransferStatus = SimTransferStatus.PENDING_SELLER_ACTION;
                    lockedTrade.LiquidationDeadline = null;
                }
                else
                {
                    lockedTrade.SimTransfer.SimTransferStatus = SimTransferStatus.PENDING_BUYER_ACTION;
                }

                await _unitOfWork.TransferProofReviews.TryEnqueueOutboxMessageAsync(new TransferProofOutboxMessage
                {
                    DeduplicationKey = $"PROOF_WITHDRAWN:{proofId:N}:{casResult.NewVersion}",
                    MessageType = "PROOF_WITHDRAWN_POST_COMMIT",
                    TradeId = lockedTrade.Id,
                    TransferProofId = proofId,
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        tradeId = lockedTrade.Id,
                        auctionId = lockedTrade.AuctionId,
                        proofId,
                        isSellerProof
                    }),
                    CreatedAtUtc = now
                }, cancellationToken);

                await _unitOfWork.SaveChangesAsync(cancellationToken);
                await _unitOfWork.CommitTransactionAsync(cancellationToken);
            }
            catch (TransferProofStateConflictException)
            {
                throw;
            }
            catch (NotFoundException)
            {
                throw;
            }
            catch (BadRequestException)
            {
                throw;
            }
            catch
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                throw;
            }

            // Mọi side effect ngoài DB (hủy delay job LIQUIDATION_DEADLINE, gửi thông báo) do TransferProofOutboxBackgroundWorker thực thi bền vững!
            _unitOfWork.ClearChangeTracker();
            var freshTrade = await _unitOfWork.TradeTransactions.GetByAuctionIdAsync(auctionId, cancellationToken) ?? initialTrade;

            _logger.LogInformation(
                "[SimTransfer] Người dùng {UserId} đã thu hồi bộ bằng chứng {ProofId} ({ProofType}) của giao dịch {TradeCode}",
                request.UserId, proofId, initialProof.ProofType, freshTrade.TradeTransactionCode);

            return SimTransferMappingHelper.BuildSimTransferDetailsDto(
                freshTrade,
                request.UserId,
                isAdmin: false,
                platformFeePercent: _feeSettings.DefaultFeePercent,
                message: "Đã thu hồi bộ bằng chứng đang chờ thành công. Bạn có thể tải lên bộ bằng chứng mới.");
        }

        // Legacy non-strict path
        var proof = initialProof;
        var trade = initialTrade;

        if (trade.SimTransfer == null)
        {
            throw new BadRequestException("Tiến trình bàn giao SIM chưa được khởi tạo cho giao dịch này.");
        }

        if (trade.SimTransfer.SimTransferStatus == SimTransferStatus.COMPLETED)
        {
            throw new BadRequestException("Giao dịch chuyển nhượng SIM đã hoàn tất, không thể thu hồi bằng chứng.");
        }

        if (trade.SimTransfer.SimTransferStatus == SimTransferStatus.CANCELLED)
        {
            throw new BadRequestException("Giao dịch chuyển nhượng SIM đã bị hủy bỏ.");
        }

        if (proof.ProofStatus != ProofStatus.PENDING)
        {
            throw new BadRequestException($"Chỉ có thể thu hồi bộ bằng chứng đang chờ duyệt (PENDING). Trạng thái hiện tại: {proof.ProofStatus}.");
        }

        proof.ProofStatus = ProofStatus.WITHDRAWN;
        proof.WithdrawnAt = now;

        if (isSellerProof)
        {
            trade.SimTransfer.SimTransferStatus = SimTransferStatus.PENDING_SELLER_ACTION;
            trade.LiquidationDeadline = null;
            await _delayQueue.CancelJobAsync(trade.AuctionId, AuctionDelayJobTypes.LIQUIDATION_DEADLINE, cancellationToken);
        }
        else
        {
            trade.SimTransfer.SimTransferStatus = SimTransferStatus.PENDING_BUYER_ACTION;
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "[SimTransfer] Người dùng {UserId} đã thu hồi bộ bằng chứng {ProofId} ({ProofType}) của giao dịch {TradeCode}",
            request.UserId, proof.Id, proof.ProofType, trade.TradeTransactionCode);

        if (_notificationService != null)
        {
            try
            {
                var isSeller = proof.ProofType == TransferProofType.SELLER_HANDOVER;
                var counterpartyId = isSeller ? trade.BuyerId : trade.SellerId;
                var phone = trade.SimNumber?.PhoneNumber;
                var metadata = new
                {
                    tradeId = trade.Id,
                    tradeCode = trade.TradeTransactionCode,
                    auctionId = trade.AuctionId,
                    simNumber = phone,
                    proofId = proof.Id,
                    proofType = proof.ProofType.ToString(),
                    stage = isSeller ? "SELLER_PROOF_WITHDRAWN" : "BUYER_PROOF_WITHDRAWN"
                };

                var partyTitle = isSeller
                    ? "Người bán đã thu hồi biên bản sang tên SIM"
                    : "Người mua đã thu hồi ảnh nghiệm thu SIM";
                var partyContent = isSeller
                    ? $"Người bán đã thu hồi bộ bằng chứng sang tên đang chờ duyệt cho SIM {phone} (Mã GD: {trade.TradeTransactionCode}) để cập nhật lại hồ sơ."
                    : $"Người mua đã thu hồi bộ ảnh nghiệm thu đang chờ duyệt cho SIM {phone} (Mã GD: {trade.TradeTransactionCode}) để tải lại ảnh mới.";

                await _notificationService.SendNotificationAsync(
                    counterpartyId,
                    NotificationType.TRANSFER_PROOF_WITHDRAWN,
                    partyTitle,
                    partyContent,
                    actionUrl: $"/trade/{trade.Id}",
                    referenceType: "TradeTransaction",
                    referenceId: trade.Id,
                    metadata: metadata,
                    sendEmail: false,
                    cancellationToken: cancellationToken);

                await _notificationService.SendNotificationToRolesAsync(
                    new[] { UserRole.ADMIN, UserRole.CONSULTANT },
                    NotificationType.TRANSFER_PROOF_WITHDRAWN,
                    "Bộ bằng chứng chờ duyệt đã được thu hồi",
                    $"{(isSeller ? "Người bán" : "Người mua")} đã thu hồi bộ bằng chứng chờ duyệt của SIM {phone} (Mã GD: {trade.TradeTransactionCode}).",
                    actionUrl: $"/transfer-review?tradeId={trade.Id}",
                    referenceType: "TradeTransaction",
                    referenceId: trade.Id,
                    metadata: metadata,
                    sendEmail: false,
                    excludeUserId: request.UserId,
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[WithdrawProof] Lỗi khi gửi thông báo thu hồi bằng chứng cho Trade {TradeCode}", trade.TradeTransactionCode);
            }
        }

        return SimTransferMappingHelper.BuildSimTransferDetailsDto(
            trade,
            request.UserId,
            isAdmin: false,
            platformFeePercent: _feeSettings.DefaultFeePercent,
            message: "Đã thu hồi bộ bằng chứng đang chờ thành công. Bạn có thể tải lên bộ bằng chứng mới.");
    }
}
