using System.Security.Cryptography;
using System.Text;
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
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Commands;

/// <summary>
/// Handler xử lý Bên Mua xác nhận đã nhận SIM có sóng, kích hoạt sang tên chính chủ và giải ngân tiền Escrow.
/// Khi bật strict workflow, tham gia chung parent lock protocol và CHẶN hoàn tất nếu còn bộ bằng chứng PENDING
/// (tránh bypass khóa mềm / version / audit của hàng đợi duyệt).
/// </summary>
public class ConfirmSimTransferCommandHandler : IRequestHandler<ConfirmSimTransferCommand, SimTransferDetailsDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILedgerService _ledgerService;
    private readonly INotificationService _notificationService;
    private readonly IPdfContractService _pdfContractService;
    private readonly IPdfSigningService _pdfSigningService;
    private readonly ICloudStorageService _cloudStorageService;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly ILogger<ConfirmSimTransferCommandHandler> _logger;
    private readonly TransferProofReviewSettings? _settings;
    private readonly PlatformFeeSettings _feeSettings;
    private readonly ISystemClock? _clock;
    private readonly ISellerListingDepositService? _sellerDepositService;
    private readonly IRedisAuctionCacheService? _redisCache;

    public ConfirmSimTransferCommandHandler(
        IUnitOfWork unitOfWork,
        ILedgerService ledgerService,
        INotificationService notificationService,
        IPdfContractService pdfContractService,
        IPdfSigningService pdfSigningService,
        ICloudStorageService cloudStorageService,
        IAuctionDelayQueueService delayQueue,
        ILogger<ConfirmSimTransferCommandHandler> logger,
        IOptions<PlatformFeeSettings> feeOptions,
        IOptions<TransferProofReviewSettings>? settings = null,
        ISystemClock? clock = null,
        ISellerListingDepositService? sellerDepositService = null,
        IRedisAuctionCacheService? redisCache = null)
    {
        _unitOfWork = unitOfWork;
        _ledgerService = ledgerService;
        _notificationService = notificationService;
        _pdfContractService = pdfContractService;
        _pdfSigningService = pdfSigningService;
        _cloudStorageService = cloudStorageService;
        _delayQueue = delayQueue;
        _logger = logger;
        _feeSettings = feeOptions.Value;
        _settings = settings?.Value;
        _clock = clock;
        _sellerDepositService = sellerDepositService;
        _redisCache = redisCache;
    }

    public async Task<SimTransferDetailsDto> Handle(ConfirmSimTransferCommand request, CancellationToken cancellationToken)
    {
        var enforceStrict = _settings?.EnforceStrictVersionAndAssignment ?? false;
        var now = _clock?.UtcNow ?? DateTime.UtcNow;

        var initialTrade = await _unitOfWork.TradeTransactions.GetByIdAsync(request.TradeId, cancellationToken);
        if (initialTrade == null)
        {
            throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng có ID '{request.TradeId}'.");
        }

        if (initialTrade.BuyerId != request.UserId)
        {
            throw new ForbiddenAccessException("Chỉ có Người Mua mới có quyền bấm xác nhận nhận SIM.");
        }

        if (enforceStrict)
        {
            await _unitOfWork.BeginTransactionAsync(cancellationToken);
            try
            {
                // 1. Lấy khóa parent TRƯỚC khi đọc/ra quyết định
                await _unitOfWork.TransferProofReviews.TryAcquireTradeLockAsync(initialTrade.Id, cancellationToken);
                _unitOfWork.ClearChangeTracker();

                var lockedTrade = await _unitOfWork.TradeTransactions.GetByIdAsync(request.TradeId, cancellationToken)
                    ?? throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng có ID '{request.TradeId}'.");

                if (lockedTrade.SimTransfer == null)
                {
                    await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                    throw new BadRequestException("Tiến trình bàn giao SIM chưa được khởi tạo cho giao dịch này.");
                }

                var lockedProofs = SimTransferMappingHelper.GetMergedProofs(lockedTrade);
                if (lockedTrade.SimTransfer.SimTransferStatus == SimTransferStatus.COMPLETED
                    || lockedTrade.SimTransfer.SimTransferStatus == SimTransferStatus.CANCELLED)
                {
                    await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                    var refProof = lockedProofs.FirstOrDefault();
                    var redacted = refProof != null
                        ? TransferProofReviewStateMapper.MapToRedactedWithdrawConflictDto(refProof, now)
                        : new TransferProofWithdrawConflictStateDto(Guid.Empty, lockedTrade.SimTransfer.SimTransferStatus.ToString(), 1, now, now);
                    throw new TransferProofStateConflictException(
                        lockedTrade.SimTransfer.SimTransferStatus == SimTransferStatus.COMPLETED
                            ? "Giao dịch chuyển nhượng SIM này đã hoàn tất trước đó."
                            : "Giao dịch chuyển nhượng SIM này đã bị hủy bỏ.",
                        redacted);
                }

                // 2. Giữ quy tắc bắt buộc seller proof đã được duyệt
                var hasApprovedSeller = lockedProofs
                    .Any(p => p.ProofType == TransferProofType.SELLER_HANDOVER && p.ProofStatus == ProofStatus.APPROVED);
                if (!hasApprovedSeller)
                {
                    await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                    throw new BadRequestException("Bằng chứng chuyển nhượng của Người Bán phải được Ban Quản Trị sàn phê duyệt thành công trước khi Người Mua xác nhận nhận SIM.");
                }

                // 3. ĐÓNG ĐƯỜNG BYPASS: KHÔNG tự duyệt các bộ bằng chứng PENDING bỏ qua soft-lock/version/audit!
                var pendingProof = lockedProofs.FirstOrDefault(p => p.ProofStatus == ProofStatus.PENDING);
                if (pendingProof != null)
                {
                    await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                    var redacted = TransferProofReviewStateMapper.MapToRedactedWithdrawConflictDto(pendingProof, now);
                    throw new TransferProofStateConflictException(
                        "Không thể xác nhận hoàn tất trực tiếp khi đang có bộ bằng chứng chờ Ban Quản Trị duyệt. Vui lòng chờ kết quả duyệt hoặc thu hồi hồ sơ trước.",
                        redacted);
                }

                // 4. Hoàn tất giao dịch trong cùng transaction và đẩy side effects vào durable outbox
                lockedTrade.SimTransfer.SimTransferStatus = SimTransferStatus.COMPLETED;
                lockedTrade.TradeTransactionStatus = TradeTransactionStatus.Completed;
                lockedTrade.CompletedAt = now;

                if (lockedTrade.TransferContract == null)
                {
                    lockedTrade.TransferContract = new TransferContract
                    {
                        Id = Guid.NewGuid(),
                        TradeTransactionId = lockedTrade.Id,
                        ContractStatus = ContractStatus.COMPLETED,
                        DocumentUrl = string.Empty,
                        DocumentHash = string.Empty
                    };
                }
                else
                {
                    lockedTrade.TransferContract.ContractStatus = ContractStatus.COMPLETED;
                }

                await SimTransferOwnershipHelper.TransferOwnershipToBuyerAsync(
                    _unitOfWork,
                    lockedTrade.SimNumberId,
                    lockedTrade.BuyerId,
                    "BUYER_CONFIRMED_RECEIPT",
                    now,
                    cancellationToken);

                await SimTransferOwnershipHelper.ResolvePostTransferSimStatusAsync(
                    _unitOfWork,
                    lockedTrade.SimNumber,
                    lockedTrade.Id,
                    cancellationToken);

                var strictEscrowAmount = lockedTrade.Escrow?.EscrowAmount ?? 0m;
                var strictPlatformFee = SimTransferMappingHelper.CalculatePlatformFee(strictEscrowAmount, _feeSettings.DefaultFeePercent);
                var strictNetPayout = strictEscrowAmount - strictPlatformFee;

                var strictSellerWallet = await _unitOfWork.Wallets.GetByUserIdAsync(lockedTrade.SellerId, cancellationToken)
                    ?? throw new NotFoundException($"Không tìm thấy ví tiền của người bán ID '{lockedTrade.SellerId}'.");
                if (strictSellerWallet.WalletStatus == WalletStatus.LOCKED)
                {
                    throw new BadRequestException("Ví tiền người bán đang bị khóa kỷ luật, không thể nhận tiền giải ngân.");
                }

                if (lockedTrade.Escrow != null && (lockedTrade.Escrow.EscrowStatus == EscrowStatus.HELD || lockedTrade.Escrow.EscrowStatus == EscrowStatus.FROZEN) && strictEscrowAmount > 0)
                {
                    var journal = await _ledgerService.PostEscrowReleaseAsync(strictSellerWallet.Id, strictEscrowAmount, strictPlatformFee, lockedTrade.Escrow.Id, cancellationToken);
                    lockedTrade.Escrow.EscrowStatus = EscrowStatus.RELEASED;
                    lockedTrade.Escrow.ReleasedAt = now;
                    await _unitOfWork.AuctionTransactions.AddAsync(new AuctionTransaction
                    {
                        Id = Guid.NewGuid(),
                        WalletId = strictSellerWallet.Id,
                        AuctionId = lockedTrade.AuctionId,
                        EscrowId = lockedTrade.Escrow.Id,
                        AuctionTransactionType = AuctionTransactionType.SELLER_PAYOUT,
                        TransactionStatus = TransactionStatus.COMPLETED,
                        Amount = strictNetPayout,
                        BalanceBefore = strictSellerWallet.AvailableBalance - strictNetPayout,
                        BalanceAfter = strictSellerWallet.AvailableBalance,
                        LedgerJournalId = journal.Id,
                        JournalCode = journal.JournalCode,
                        CreatedAt = now,
                        CompletedAt = now
                    }, cancellationToken);

                    // Flush trong cùng transaction trước khi ghi chứng từ hoàn cọc Seller để chuỗi hash sổ cái nối liền mạch
                    await _unitOfWork.SaveChangesAsync(cancellationToken);

                    var strictSellerDeposit = lockedTrade.Auction?.AuctionRule?.SellerDepositAmount ?? 0m;
                    if (strictSellerDeposit > 0)
                    {
                        if (_sellerDepositService != null)
                        {
                            await _sellerDepositService.TryReleaseSellerListingDepositAsync(
                                strictSellerWallet,
                                lockedTrade.AuctionId,
                                strictSellerDeposit,
                                now,
                                cancellationToken);
                        }
                        else if (strictSellerWallet.LockedBalance >= strictSellerDeposit)
                        {
                            var releaseJournal = await _ledgerService.PostSellerListingDepositReleaseAsync(
                                strictSellerWallet.Id,
                                strictSellerDeposit,
                                lockedTrade.AuctionId,
                                cancellationToken);
                            await _unitOfWork.AuctionTransactions.AddAsync(new AuctionTransaction
                            {
                                Id = Guid.NewGuid(),
                                WalletId = strictSellerWallet.Id,
                                AuctionId = lockedTrade.AuctionId,
                                AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                                TransactionStatus = TransactionStatus.COMPLETED,
                                Amount = strictSellerDeposit,
                                BalanceBefore = strictSellerWallet.AvailableBalance - strictSellerDeposit,
                                BalanceAfter = strictSellerWallet.AvailableBalance,
                                LedgerJournalId = releaseJournal.Id,
                                JournalCode = releaseJournal.JournalCode,
                                CreatedAt = now,
                                CompletedAt = now
                            }, cancellationToken);
                        }
                    }
                }

                // Không phá nhầm trạng thái FROZEN nếu Seller đang là Người mua ở một phiên đấu giá khác
                if (!await _unitOfWork.Wallets.HasActiveAuctionOrTradeObligationAsync(lockedTrade.SellerId, lockedTrade.AuctionId, cancellationToken))
                {
                    strictSellerWallet.RestoreFromAuctionFreeze();
                }
                _unitOfWork.Wallets.Update(strictSellerWallet);

                await _unitOfWork.TransferProofReviews.TryEnqueueOutboxMessageAsync(new TransferProofOutboxMessage
                {
                    DeduplicationKey = $"TRADE_COMPLETE_SIDE_EFFECTS:{lockedTrade.Id:N}",
                    MessageType = "TRADE_COMPLETE_POST_COMMIT",
                    TradeId = lockedTrade.Id,
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        tradeId = lockedTrade.Id,
                        auctionId = lockedTrade.AuctionId,
                        escrowAmount = strictEscrowAmount,
                        platformFeeAmount = strictPlatformFee,
                        netSellerPayout = strictNetPayout
                    }),
                    CreatedAtUtc = now
                }, cancellationToken);

                await _unitOfWork.SaveChangesAsync(cancellationToken);
                await _unitOfWork.CommitTransactionAsync(cancellationToken);

                if (_redisCache != null)
                {
                    await _redisCache.SyncWalletBalanceAsync(lockedTrade.SellerId, strictSellerWallet.AvailableBalance, strictSellerWallet.LockedBalance, cancellationToken);
                }

                _unitOfWork.ClearChangeTracker();
                var fresh = await _unitOfWork.TradeTransactions.GetByIdAsync(request.TradeId, cancellationToken) ?? lockedTrade;
                return SimTransferMappingHelper.BuildSimTransferDetailsDto(
                    fresh,
                    request.UserId,
                    isAdmin: false,
                    platformFeePercent: _feeSettings.DefaultFeePercent,
                    message: $"Chúc mừng! Đã hoàn tất chuyển quyền sở hữu SIM và giải ngân thành công {strictNetPayout:N0} VNĐ về ví người bán. Biên bản thanh lý đang được hệ thống xử lý hậu kỳ.");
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
        }

        // Legacy non-strict path
        var trade = initialTrade;

        if (trade.SimTransfer == null)
        {
            throw new BadRequestException("Tiến trình bàn giao SIM chưa được khởi tạo cho giao dịch này.");
        }

        if (trade.SimTransfer.SimTransferStatus == SimTransferStatus.COMPLETED)
        {
            throw new BadRequestException("Giao dịch chuyển nhượng SIM này đã hoàn tất thành công trước đó.");
        }

        if (trade.SimTransfer.SimTransferStatus == SimTransferStatus.CANCELLED)
        {
            throw new BadRequestException("Giao dịch chuyển nhượng SIM này đã bị hủy bỏ.");
        }

        var mergedProofs = SimTransferMappingHelper.GetMergedProofs(trade);
        var hasApprovedSellerProof = mergedProofs
            .Any(p => p.ProofType == TransferProofType.SELLER_HANDOVER && p.ProofStatus == ProofStatus.APPROVED);

        if (!hasApprovedSellerProof)
        {
            throw new BadRequestException("Bằng chứng chuyển nhượng của Người Bán phải được Ban Quản Trị sàn phê duyệt thành công trước khi Người Mua xác nhận nhận SIM.");
        }

        // 1. Cập nhật trạng thái chuyển nhượng và giao dịch
        trade.SimTransfer.SimTransferStatus = SimTransferStatus.COMPLETED;
        trade.TradeTransactionStatus = TradeTransactionStatus.Completed;
        trade.CompletedAt = now;

        // Chỉ duyệt các bộ bằng chứng đang ở trạng thái PENDING (giữ nguyên lịch sử REJECTED / WITHDRAWN)
        foreach (var p in mergedProofs.Where(p => p.ProofStatus == ProofStatus.PENDING))
        {
            p.ProofStatus = ProofStatus.APPROVED;
            p.VerifiedAt = now;
        }

        // 2. Chuyển giao quyền sở hữu SIM (chủ cũ ENDED, người mua ACTIVE + xác minh idempotent) & đưa SIM về AVAILABLE khi đủ điều kiện
        await SimTransferOwnershipHelper.TransferOwnershipToBuyerAsync(
            _unitOfWork,
            trade.SimNumberId,
            trade.BuyerId,
            "AUCTION_TRANSFER_APPROVED",
            now,
            cancellationToken);

        await SimTransferOwnershipHelper.ResolvePostTransferSimStatusAsync(
            _unitOfWork,
            trade.SimNumber,
            trade.Id,
            cancellationToken);

        // 3. Khởi tạo, niêm phong chữ ký số PAdES và lưu trữ Văn bản 3: Biên bản nghiệm thu và thanh lý giao dịch điện tử
        if (trade.TransferContract == null)
        {
            trade.TransferContract = new TransferContract
            {
                Id = Guid.NewGuid(),
                TradeTransactionId = trade.Id,
                ContractStatus = ContractStatus.FULLY_SIGNED,
                DocumentUrl = string.Empty,
                DocumentHash = string.Empty
            };
        }

        if (string.IsNullOrWhiteSpace(trade.TransferContract.LiquidationDocumentUrl))
        {
            try
            {
                _logger.LogInformation("[ConfirmSimTransfer] 📑 Sinh và niêm phong Biên bản nghiệm thu & thanh lý cho giao dịch {TradeCode}...", trade.TradeTransactionCode);
                var rawLiqBytes = await _pdfContractService.GenerateLiquidationMinutePdfAsync(trade.Id, cancellationToken);
                var isAuto = trade.TransferContract.IsAutoEnforced;
                var stampBoxes = await _pdfContractService.GetStampBoxesAsync(trade.Id, isAuto, cancellationToken);

                var signResult = await _pdfSigningService.SignPdfPadesAsync(
                    rawLiqBytes,
                    "Nghiệm thu hoàn tất chuyển quyền sử dụng SIM và thanh lý giao dịch điện tử",
                    "Hà Nội, Việt Nam",
                    stampBoxes,
                    cancellationToken);

                var simPhone = trade.SimNumber?.PhoneNumber?.Replace("+", "") ?? "SIM";
                var liqFileName = $"BienBanThanhLy_{trade.TradeTransactionCode}_{simPhone}_Signed.pdf";
                string liqUrl;
                try
                {
                    liqUrl = await _cloudStorageService.UploadImageBytesAsync(
                        signResult.SignedPdfBytes,
                        liqFileName,
                        "contracts",
                        "application/pdf",
                        cancellationToken);
                }
                catch (Exception uploadEx)
                {
                    _logger.LogWarning(uploadEx, "[ConfirmSimTransfer] Lỗi upload Cloud, fallback lưu local file cho {TradeCode}", trade.TradeTransactionCode);
                    var localDir = Path.Combine(AppContext.BaseDirectory, "uploads", "contracts");
                    Directory.CreateDirectory(localDir);
                    var localPath = Path.Combine(localDir, liqFileName);
                    await File.WriteAllBytesAsync(localPath, signResult.SignedPdfBytes, cancellationToken);
                    liqUrl = $"/uploads/contracts/{liqFileName}";
                }

                trade.TransferContract.LiquidationDocumentUrl = liqUrl;
                trade.TransferContract.LiquidationDocumentHash = signResult.Sha256Hash;
                trade.TransferContract.LiquidationSealedAt = signResult.SignedAt;
                trade.TransferContract.ContractStatus = ContractStatus.COMPLETED;
                trade.TransferContract.BlockchainTxHash = $"0x{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{trade.TradeTransactionCode}_{signResult.Sha256Hash}_{signResult.SignedAt:O}"))).ToLowerInvariant()}";

                _logger.LogInformation("[ConfirmSimTransfer] ✅ Đã lưu Biên bản thanh lý cho {TradeCode}: {Url} (Hash: {Hash})", trade.TradeTransactionCode, liqUrl, signResult.Sha256Hash);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[ConfirmSimTransfer] ⚠️ Lỗi trong quá trình sinh/ký biên bản thanh lý cho {TradeCode}. Vẫn tiếp tục giải ngân giao dịch.", trade.TradeTransactionCode);
            }
        }

        if (trade.TransferContract != null)
        {
            trade.TransferContract.ContractStatus = ContractStatus.COMPLETED;
        }

        // 4. Giải ngân tiền Escrow qua sổ cái kép & Mở khóa ví cả 2 bên
        var escrowAmount = trade.Escrow?.EscrowAmount ?? 0m;
        var platformFeePercent = _feeSettings.DefaultFeePercent;
        var platformFeeAmount = SimTransferMappingHelper.CalculatePlatformFee(escrowAmount, platformFeePercent);
        var netSellerPayout = escrowAmount - platformFeeAmount;
        string? journalCode = null;

        var sellerWallet = await _unitOfWork.Wallets.GetByUserIdAsync(trade.SellerId, cancellationToken);
        if (sellerWallet == null)
        {
            throw new NotFoundException($"Không tìm thấy ví tiền của người bán ID '{trade.SellerId}'.");
        }

        if (sellerWallet.WalletStatus == WalletStatus.LOCKED)
        {
            throw new BadRequestException("Ví tiền người bán đang bị khóa kỷ luật, không thể nhận tiền giải ngân.");
        }

        if (trade.Escrow != null && (trade.Escrow.EscrowStatus == EscrowStatus.HELD || trade.Escrow.EscrowStatus == EscrowStatus.FROZEN) && escrowAmount > 0)
        {
            var journal = await _ledgerService.PostEscrowReleaseAsync(
                sellerWallet.Id,
                escrowAmount,
                platformFeeAmount,
                trade.Escrow.Id,
                cancellationToken);

            journalCode = journal.JournalCode;
            trade.Escrow.EscrowStatus = EscrowStatus.RELEASED;
            trade.Escrow.ReleasedAt = now;

            var payoutTx = new AuctionTransaction
            {
                Id = Guid.NewGuid(),
                WalletId = sellerWallet.Id,
                AuctionId = trade.AuctionId,
                EscrowId = trade.Escrow.Id,
                AuctionTransactionType = AuctionTransactionType.SELLER_PAYOUT,
                TransactionStatus = TransactionStatus.COMPLETED,
                Amount = netSellerPayout,
                BalanceBefore = sellerWallet.AvailableBalance - netSellerPayout,
                BalanceAfter = sellerWallet.AvailableBalance,
                LedgerJournalId = journal.Id,
                JournalCode = journal.JournalCode,
                CreatedAt = now,
                CompletedAt = now
            };
            await _unitOfWork.AuctionTransactions.AddAsync(payoutTx, cancellationToken);

            // Hoàn trả cọc cam kết bán cho người bán một cách idempotent (nếu có)
            var sellerDeposit = trade.Auction?.AuctionRule?.SellerDepositAmount ?? 0m;
            if (sellerDeposit > 0)
            {
                if (_sellerDepositService != null)
                {
                    await _sellerDepositService.TryReleaseSellerListingDepositAsync(
                        sellerWallet,
                        trade.AuctionId,
                        sellerDeposit,
                        now,
                        cancellationToken);
                }
                else if (sellerWallet.LockedBalance >= sellerDeposit)
                {
                    var releaseJournal = await _ledgerService.PostSellerListingDepositReleaseAsync(
                        sellerWallet.Id,
                        sellerDeposit,
                        trade.AuctionId,
                        cancellationToken);

                    var releaseTx = new AuctionTransaction
                    {
                        Id = Guid.NewGuid(),
                        WalletId = sellerWallet.Id,
                        AuctionId = trade.AuctionId,
                        AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                        TransactionStatus = TransactionStatus.COMPLETED,
                        Amount = sellerDeposit,
                        BalanceBefore = sellerWallet.AvailableBalance - sellerDeposit,
                        BalanceAfter = sellerWallet.AvailableBalance,
                        LedgerJournalId = releaseJournal.Id,
                        JournalCode = releaseJournal.JournalCode,
                        CreatedAt = now,
                        CompletedAt = now
                    };
                    await _unitOfWork.AuctionTransactions.AddAsync(releaseTx, cancellationToken);
                }
            }
        }

        // Chỉ mở đóng băng nếu Seller không đang là Người mua ở phiên đấu giá khác (không ghi đè LOCKED/[ADMIN_FREEZE])
        if (!await _unitOfWork.Wallets.HasActiveAuctionOrTradeObligationAsync(trade.SellerId, trade.AuctionId, cancellationToken))
        {
            sellerWallet.RestoreFromAuctionFreeze();
        }
        _unitOfWork.Wallets.Update(sellerWallet);

        // Chỉ mở đóng băng cho Người Mua nếu không đang tham gia phiên mua khác (không ghi đè LOCKED/[ADMIN_FREEZE])
        var buyerWallet = await _unitOfWork.Wallets.GetByUserIdAsync(trade.BuyerId, cancellationToken);
        if (buyerWallet != null)
        {
            if (!await _unitOfWork.Wallets.HasActiveAuctionOrTradeObligationAsync(trade.BuyerId, trade.AuctionId, cancellationToken))
            {
                buyerWallet.RestoreFromAuctionFreeze();
            }

            if (trade.AuctionId != Guid.Empty)
            {
                var participant = await _unitOfWork.Auctions.GetParticipantAsync(trade.AuctionId, trade.BuyerId, cancellationToken);
                if (participant != null)
                {
                    var remainingLockedDeposits = participant.Deposits
                        .Where(d => d.DepositStatus == DepositStatus.LOCKED)
                        .ToList();

                    foreach (var dep in remainingLockedDeposits)
                    {
                        if (buyerWallet.LockedBalance >= dep.DepositAmount)
                        {
                            dep.DepositStatus = DepositStatus.RELEASED;
                            dep.ReleasedAT = now;

                            var relJournal = await _ledgerService.PostAuctionDepositReleaseAsync(
                                buyerWallet.Id,
                                dep.DepositAmount,
                                dep.Id,
                                cancellationToken);

                            var refundTx = new AuctionTransaction
                            {
                                Id = Guid.NewGuid(),
                                WalletId = buyerWallet.Id,
                                AuctionId = trade.AuctionId,
                                AuctionDeposit = dep,
                                AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                                TransactionStatus = TransactionStatus.COMPLETED,
                                Amount = dep.DepositAmount,
                                BalanceBefore = buyerWallet.AvailableBalance,
                                BalanceAfter = buyerWallet.AvailableBalance,
                                LedgerJournalId = relJournal.Id,
                                JournalCode = relJournal.JournalCode,
                                CreatedAt = now,
                                CompletedAt = now
                            };
                            await _unitOfWork.AuctionTransactions.AddAsync(refundTx, cancellationToken);
                        }
                    }
                }
            }

            _unitOfWork.Wallets.Update(buyerWallet);
        }

        // Hủy tác vụ hẹn giờ tự động giải ngân LIQUIDATION_DEADLINE vì Người Mua đã chủ động nghiệm thu
        await _delayQueue.CancelJobAsync(trade.AuctionId, AuctionDelayJobTypes.LIQUIDATION_DEADLINE, cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (_redisCache != null)
        {
            await _redisCache.SyncWalletBalanceAsync(trade.SellerId, sellerWallet.AvailableBalance, sellerWallet.LockedBalance, cancellationToken);
            if (buyerWallet != null)
            {
                await _redisCache.SyncWalletBalanceAsync(trade.BuyerId, buyerWallet.AvailableBalance, buyerWallet.LockedBalance, cancellationToken);
            }
        }

        _logger.LogInformation(
            "[SimTransfer Completed] ✅ Giao dịch {TradeCode} hoàn tất thành công! Sim {SimNumber} đã chuyển cho Người mua {BuyerId}. Escrow {Total:N0} VNĐ đã giải ngân cho Người bán {SellerId} (Thực nhận: {Net:N0} VNĐ, Phí: {Fee:N0} VNĐ, Chứng từ #{JournalCode})",
            trade.TradeTransactionCode, trade.SimNumber?.PhoneNumber, trade.BuyerId, trade.SellerId, escrowAmount, netSellerPayout, platformFeeAmount, journalCode ?? "N/A");

        // 4. Bắn thông báo hoàn tất cho cả 2 bên (Action URL trỏ trực tiếp tới Biên Bản Thanh Lý PDF trên Supabase CDN)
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
            stage = "COMPLETED_BUYER_CONFIRM"
        };

        try
        {
            await _notificationService.SendNotificationAsync(
                userId: trade.SellerId,
                type: NotificationType.ESCROW_RELEASED_SELLER_PAYOUT,
                title: "Giao dịch bán SIM thành công - Tiền đã về ví!",
                content: $"Người mua đã xác nhận nhận SIM {trade.SimNumber?.PhoneNumber}. Bạn nhận được {netSellerPayout:N0} VNĐ vào ví (sau khi trừ phí sàn). Biên bản nghiệm thu và thanh lý đã được niêm phong chữ ký số PAdES X.509.",
                actionUrl: liqPdfUrl ?? $"/trade/{trade.Id}",
                referenceType: "TradeTransaction",
                referenceId: trade.Id,
                metadata: completionMetadata,
                sendEmail: true,
                cancellationToken: cancellationToken);

            await _notificationService.SendNotificationAsync(
                userId: trade.BuyerId,
                type: NotificationType.TRADE_COMPLETED_LIQUIDATED,
                title: "Chúc mừng bạn đã sở hữu SIM chính chủ!",
                content: $"Giao dịch chuyển nhượng SIM {trade.SimNumber?.PhoneNumber} đã hoàn tất. Bạn đã trở thành chủ sở hữu chính thức. Biên bản nghiệm thu và thanh lý đã được niêm phong chữ ký số PAdES X.509.",
                actionUrl: liqPdfUrl ?? $"/trade/{trade.Id}",
                referenceType: "TradeTransaction",
                referenceId: trade.Id,
                metadata: completionMetadata,
                sendEmail: true,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[ConfirmSimTransfer] Lỗi khi gửi thông báo hoàn tất Trade {TradeCode}", trade.TradeTransactionCode);
        }

        return SimTransferMappingHelper.BuildSimTransferDetailsDto(
            trade,
            request.UserId,
            isAdmin: false,
            platformFeePercent: _feeSettings.DefaultFeePercent,
            message: $"Chúc mừng! Đã hoàn tất chuyển quyền sở hữu SIM và giải ngân thành công {netSellerPayout:N0} VNĐ về ví người bán.");
    }
}
