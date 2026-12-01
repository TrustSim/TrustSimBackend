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
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Commands;

/// <summary>
/// Handler hoàn tất ký số hợp đồng bằng VNPT SmartCA (dùng chung cho cả API Polling kiểm tra trạng thái và Webhook Callback từ VNPT SmartCA).
/// Đảm bảo tính Idempotent tuyệt đối khi Webhook và Polling gọi đồng thời.
/// </summary>
public class CompleteSmartCaContractSignCommandHandler : IRequestHandler<CompleteSmartCaContractSignCommand, SignContractResultDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISmartCaService _smartCaService;
    private readonly ISmartCaSessionStore _sessionStore;
    private readonly ISmartCaSignatureVerifier _signatureVerifier;
    private readonly IContractSigningQueueService _signingQueue;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly TradeDeadlineSettings _deadlineSettings;
    private readonly SmartCaSettings _smartCaSettings;
    private readonly ILogger<CompleteSmartCaContractSignCommandHandler> _logger;

    public CompleteSmartCaContractSignCommandHandler(
        IUnitOfWork unitOfWork,
        ISmartCaService smartCaService,
        ISmartCaSessionStore sessionStore,
        ISmartCaSignatureVerifier signatureVerifier,
        IContractSigningQueueService signingQueue,
        IAuctionDelayQueueService delayQueue,
        IOptions<TradeDeadlineSettings> deadlineSettingsOptions,
        ILogger<CompleteSmartCaContractSignCommandHandler> logger,
        IOptions<SmartCaSettings>? smartCaSettingsOptions = null)
    {
        _unitOfWork = unitOfWork;
        _smartCaService = smartCaService;
        _sessionStore = sessionStore;
        _signatureVerifier = signatureVerifier;
        _signingQueue = signingQueue;
        _delayQueue = delayQueue;
        _deadlineSettings = deadlineSettingsOptions.Value;
        _smartCaSettings = smartCaSettingsOptions?.Value ?? new SmartCaSettings();
        _logger = logger;
    }

    public async Task<SignContractResultDto> Handle(
        CompleteSmartCaContractSignCommand request,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.WebhookSpId) &&
            !string.IsNullOrWhiteSpace(_smartCaSettings.SpId) &&
            !string.Equals(request.WebhookSpId.Trim(), _smartCaSettings.SpId.Trim(), StringComparison.Ordinal))
        {
            throw new ForbiddenAccessException("Nguồn callback VNPT SmartCA không hợp lệ (sp_id không khớp).");
        }

        if (request.WebhookStatusCode.HasValue && request.WebhookStatusCode.Value != 200)
        {
            throw new BadRequestException($"Giao dịch ký số VNPT SmartCA không thành công hoặc đã bị người dùng từ chối (StatusCode: {request.WebhookStatusCode.Value}).");
        }

        var session = await _sessionStore.GetAsync(request.TranCodeOrTransactionId, cancellationToken);
        if (session == null)
            throw new NotFoundException($"Không tìm thấy phiên giao dịch ký số SmartCA ứng với mã '{request.TranCodeOrTransactionId}'.");
        if (session.ExpiresAtUtc <= DateTime.UtcNow)
            throw new BadRequestException("Phiên giao dịch ký số VNPT SmartCA đã hết hạn. Vui lòng khởi tạo lại.");
        if (request.TradeId.HasValue && request.TradeId.Value != session.TradeId)
            throw new ForbiddenAccessException("Mã giao dịch ký không thuộc hợp đồng này.");
        if (request.UserId.HasValue && request.UserId.Value != session.UserId)
            throw new ForbiddenAccessException("Mã giao dịch ký không thuộc người dùng này.");
        if (!string.IsNullOrWhiteSpace(request.SerialNumber) &&
            !string.Equals(request.SerialNumber, session.SerialNumber, StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenAccessException("Chứng thư ký không khớp phiên giao dịch.");
        if (!string.IsNullOrWhiteSpace(request.WebhookDocId) &&
            !string.Equals(request.WebhookDocId, session.DocId, StringComparison.Ordinal))
            throw new ForbiddenAccessException("Tài liệu ký không khớp phiên giao dịch.");
        var tradeId = session.TradeId;

        var trade = await _unitOfWork.TradeTransactions.GetByIdAsync(tradeId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng có ID '{tradeId}'.");

        var userId = session.UserId;
        var isBuyer = trade.BuyerId == userId;
        var isSeller = trade.SellerId == userId;

        if (!isBuyer && !isSeller)
        {
            throw new ForbiddenAccessException("Người dùng không phải là Bên Mua hoặc Bên Bán của giao dịch này.");
        }

        var role = isBuyer ? SignatureRole.BUYER : SignatureRole.SELLER;

        if (trade.TransferContract == null)
        {
            var newContract = new TransferContract
            {
                Id = Guid.NewGuid(),
                TradeTransactionId = trade.Id,
                ContractStatus = ContractStatus.DRAFT
            };
            await _unitOfWork.TradeTransactions.AddTransferContractAsync(newContract, cancellationToken);
            trade.TransferContract = newContract;
        }

        // Idempotency Check: Nếu vai trò này đã được ghi nhận chữ ký trước đó (ví dụ Webhook vừa xử lý xong trước Polling 50ms)
        var existingSig = trade.TransferContract.DigitalSignatures.FirstOrDefault(s => s.SignatureRole == role);
        if (existingSig != null)
        {
            var alreadyFullySigned = trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.BUYER)
                                  && trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.SELLER);

            return new SignContractResultDto(
                trade.Id,
                trade.TradeTransactionCode,
                role.ToString(),
                existingSig.SignedAt,
                alreadyFullySigned,
                trade.TransferContract.ContractStatus.ToString(),
                "Chữ ký số VNPT SmartCA của bạn đã được ghi nhận thành công.");
        }

        // Webhook là tín hiệu đánh thức; chỉ cổng SmartCA được tin cậy để xác nhận chữ ký.
        var statusResult = await _smartCaService.GetSignTransactionStatusAsync(
            session.TranCode, cancellationToken);
        var firstSig = statusResult.Signatures.FirstOrDefault(s =>
            string.Equals(s.DocId, session.DocId, StringComparison.Ordinal));
        if (!statusResult.IsCompleted || string.IsNullOrWhiteSpace(firstSig?.SignatureValueBase64))
            throw new BadRequestException(
                "Đang chờ người dùng xác nhận ký số trên ứng dụng di động VNPT SmartCA (sig_wait_for_user_confirm).");

        var signatureValueBase64 = firstSig.SignatureValueBase64.Trim();

        // Chống callback giả mạo gửi kèm signature_value khác với giá trị xác nhận từ cổng VNPT SmartCA
        if (!string.IsNullOrWhiteSpace(request.WebhookSignatureValueBase64) &&
            !string.Equals(request.WebhookSignatureValueBase64.Trim(), signatureValueBase64, StringComparison.Ordinal))
        {
            throw new ForbiddenAccessException("Giá trị chữ ký trong callback không khớp với dữ liệu từ cổng VNPT SmartCA.");
        }

        var now = DateTime.UtcNow;

        // Xác minh mật mã chữ ký số với chứng thư X.509 đã chọn và đúng mã băm SHA-256 của tài liệu gốc
        var verification = _signatureVerifier.Verify(
            signatureValueBase64,
            session.DataToBeSignedHex,
            session.CertificateDataBase64,
            session.SerialNumber,
            now);

        if (!verification.IsValid)
        {
            _logger.LogWarning(
                "[SmartCA Sign] Từ chối chữ ký không hợp lệ cho giao dịch {TradeCode}, Role={Role}, TranCode={TranCode}: {Reason}",
                trade.TradeTransactionCode, role, session.TranCode, verification.ErrorMessage);
            throw new ForbiddenAccessException($"Xác minh chữ ký số VNPT SmartCA thất bại: {verification.ErrorMessage}");
        }

        // Đối chiếu mã băm tài liệu đã ký với bản chụp PDF gốc (nếu có) và chữ ký SmartCA của bên kia
        var canonicalSnapshot = await _sessionStore.GetContractSnapshotAsync(trade.Id, cancellationToken);
        if (canonicalSnapshot != null &&
            !string.Equals(canonicalSnapshot.Sha256Hex, session.DataToBeSignedHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new ForbiddenAccessException("Mã băm tài liệu được ký không khớp với bản chụp PDF hợp đồng gốc.");
        }

        foreach (var peerSig in trade.TransferContract.DigitalSignatures.Where(s =>
                     string.Equals(s.AuthMethod, "VNPT_SMARTCA", StringComparison.OrdinalIgnoreCase)))
        {
            var peerDocHash = TryExtractSignedDocumentHash(peerSig.AuditMetadataJson);
            if (!string.IsNullOrWhiteSpace(peerDocHash) &&
                !string.Equals(peerDocHash, session.DataToBeSignedHex, StringComparison.OrdinalIgnoreCase))
            {
                throw new ForbiddenAccessException("Mã băm tài liệu được ký không khớp với bản hợp đồng mà bên còn lại đã ký.");
            }
        }

        var docId = session.DocId;

        var serialNumber = !string.IsNullOrWhiteSpace(request.SerialNumber)
            ? request.SerialNumber
            : session.SerialNumber;

        var sigHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signatureValueBase64))).ToLowerInvariant();

        var auditJson = JsonSerializer.Serialize(new
        {
            Provider = "VNPT_SMARTCA",
            SignatureModel = "SMARTCA_DETACHED_HASH_SIGNATURE_WITH_PLATFORM_PADES_SEAL",
            TradeCode = trade.TradeTransactionCode,
            UserId = userId,
            Role = role.ToString(),
            TranCode = session.TranCode,
            TransactionId = session.TransactionId,
            DocId = docId,
            SerialNumber = serialNumber,
            CertificateDataBase64 = session.CertificateDataBase64,
            SignedDocumentHash = session.DataToBeSignedHex,
            VerificationAlgorithm = verification.Algorithm,
            CertificateThumbprint = verification.CertificateThumbprint,
            Timestamp = now
        });

        var signature = new DigitalSignature
        {
            Id = Guid.NewGuid(),
            TransferContractId = trade.TransferContract.Id,
            UserId = userId,
            SignatureRole = role,
            AuthMethod = "VNPT_SMARTCA",
            IpAddress = request.IpAddress ?? session?.IpAddress ?? "unknown",
            UserAgent = request.UserAgent ?? session?.UserAgent ?? "VNPT_SmartCA_Gateway",
            OtpCodeHash = sigHash,
            OtpVerifiedAt = now,
            SignedAt = now,
            AuditMetadataJson = auditJson,
            PublicKey = $"SMARTCA_SERIAL:{serialNumber}",
            CryptographicSignature = signatureValueBase64
        };

        await _unitOfWork.TradeTransactions.AddDigitalSignatureAsync(signature, cancellationToken);
        trade.TransferContract.DigitalSignatures.Add(signature);

        var hasBuyer = trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.BUYER);
        var hasSeller = trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.SELLER);
        var isFullySigned = hasBuyer && hasSeller;

        if (isFullySigned)
        {
            _logger.LogInformation(
                "[SmartCA Sign] ✅ Cả Bên Mua và Bên Bán đã hoàn tất ký số giao dịch {TradeCode}. Chuyển FULLY_SIGNED và đẩy task niêm phong PAdES!",
                trade.TradeTransactionCode);

            trade.TransferContract.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TradeTransactionStatus = TradeTransactionStatus.PendingTransfer;

            var transferDeadline = now.AddHours(_deadlineSettings.TransferDeadlineHours);
            trade.TransferDeadline = transferDeadline;

            if (trade.SimTransfer == null)
            {
                var simTransfer = new SimTransfer
                {
                    Id = Guid.NewGuid(),
                    TradeTransactionId = trade.Id,
                    StartAt = now,
                    Deadline = transferDeadline,
                    SimTransferStatus = SimTransferStatus.PENDING_SELLER_ACTION
                };
                await _unitOfWork.TradeTransactions.AddSimTransferAsync(simTransfer, cancellationToken);
                trade.SimTransfer = simTransfer;
            }
            else
            {
                trade.SimTransfer.Deadline = transferDeadline;
            }

            await _delayQueue.CancelJobAsync(trade.AuctionId, AuctionDelayJobTypes.SIGNING_DEADLINE, cancellationToken);
            await _delayQueue.EnqueueJobAsync(new AuctionDelayJob
            {
                AuctionId = trade.AuctionId,
                JobType = AuctionDelayJobTypes.TRANSFER_DEADLINE,
                ExecuteAt = transferDeadline,
                ExtraData = trade.Id.ToString()
            }, cancellationToken);

            await _signingQueue.EnqueueContractSigningTaskAsync(trade.Id, isAutoEnforced: false, cancellationToken);
        }
        else
        {
            trade.TransferContract.ContractStatus = ContractStatus.PARTIALLY_SIGNED;
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        var message = isFullySigned
            ? "Cả 2 bên đã hoàn tất ký số VNPT SmartCA (bằng chứng chữ ký hash đã được xác minh và lưu trữ). Hệ thống đang đóng dấu niêm phong PAdES X.509 của nền tảng TrustSim lên bản PDF gốc."
            : $"Bạn ({role}) đã ký số bằng VNPT SmartCA thành công. Đang chờ bên còn lại hoàn tất ký hợp đồng.";

        return new SignContractResultDto(
            trade.Id,
            trade.TradeTransactionCode,
            role.ToString(),
            now,
            isFullySigned,
            trade.TransferContract.ContractStatus.ToString(),
            message);
    }

    private static string? TryExtractSignedDocumentHash(string? auditMetadataJson)
    {
        if (string.IsNullOrWhiteSpace(auditMetadataJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(auditMetadataJson);
            if (doc.RootElement.TryGetProperty("SignedDocumentHash", out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
            // Bỏ qua metadata không phải JSON hợp lệ
        }

        return null;
    }
}
