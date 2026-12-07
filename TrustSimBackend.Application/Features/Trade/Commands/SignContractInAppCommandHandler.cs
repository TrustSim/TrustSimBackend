using System.Collections.Concurrent;
using System.Security.Cryptography;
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
/// Handler ký hợp đồng In-App bằng Mã PIN 6 số + Chữ ký vẽ tay + SoftHSMv2 (không cần CCCD/SĐT/SmartCA).
/// </summary>
public sealed class SignContractInAppCommandHandler : IRequestHandler<SignContractInAppCommand, SignContractResultDto>
{
    public const string AuthMethodName = "SOFTHSM_MOBILE";

    private readonly IUnitOfWork _unitOfWork;
    private readonly IUserPinService _pinService;
    private readonly IUserMobileSigningService _mobileSigningService;
    private readonly IHandwrittenSignatureMatcher _signatureMatcher;
    private readonly IPdfContractService _pdfContractService;
    private readonly ISmartCaSessionStore? _snapshotStore;
    private readonly IContractSigningQueueService _signingQueue;
    private readonly IAuctionDelayQueueService _delayQueue;
    private readonly TradeDeadlineSettings _deadlineSettings;
    private readonly ILogger<SignContractInAppCommandHandler> _logger;
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> InProcessContractLocks = new();

    public SignContractInAppCommandHandler(
        IUnitOfWork unitOfWork,
        IUserPinService pinService,
        IUserMobileSigningService mobileSigningService,
        IHandwrittenSignatureMatcher signatureMatcher,
        IPdfContractService pdfContractService,
        IContractSigningQueueService signingQueue,
        IAuctionDelayQueueService delayQueue,
        IOptions<TradeDeadlineSettings> deadlineSettingsOptions,
        ILogger<SignContractInAppCommandHandler> logger,
        ISmartCaSessionStore? snapshotStore = null)
    {
        _unitOfWork = unitOfWork;
        _pinService = pinService;
        _mobileSigningService = mobileSigningService;
        _signatureMatcher = signatureMatcher;
        _pdfContractService = pdfContractService;
        _signingQueue = signingQueue;
        _delayQueue = delayQueue;
        _deadlineSettings = deadlineSettingsOptions.Value;
        _logger = logger;
        _snapshotStore = snapshotStore;
    }

    public async Task<SignContractResultDto> Handle(SignContractInAppCommand request, CancellationToken cancellationToken)
    {
        var initialTrade = await _unitOfWork.TradeTransactions.GetByIdAsync(request.TradeId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng có ID '{request.TradeId}'.");

        if (initialTrade.TradeTransactionStatus != TradeTransactionStatus.PendingSignature)
        {
            throw new BadRequestException("Giao dịch không ở trạng thái chờ ký hợp đồng.");
        }

        var isBuyer = initialTrade.BuyerId == request.UserId;
        var isSeller = initialTrade.SellerId == request.UserId;
        if (!isBuyer && !isSeller)
        {
            throw new ForbiddenAccessException("Bạn không phải là Bên Mua hoặc Bên Bán của giao dịch này.");
        }

        var role = isBuyer ? SignatureRole.BUYER : SignatureRole.SELLER;

        if (initialTrade.TransferContract != null &&
            initialTrade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == role))
        {
            throw new BadRequestException("Bạn đã ký xác nhận hợp đồng này rồi.");
        }

        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy thông tin tài khoản người dùng.");

        // 1. Xác thực mã PIN 6 số
        await _pinService.VerifyAndEnforcePinAsync(user, request.Pin, cancellationToken);

        // 2. Lấy chữ ký số đang kích hoạt (IsActive = true)
        var activeProfile = user.UserSecurityProfiles.FirstOrDefault(
            p => p.IsActive && p.UserSecurityProfileStatus == UserSecurityProfileStatus.ACTIVE);

        if (activeProfile == null || string.IsNullOrWhiteSpace(activeProfile.HsmKeyLabel))
        {
            throw new BadRequestException("Bạn chưa có chữ ký số đang kích hoạt. Vui lòng tạo và kích hoạt chữ ký số trước khi ký hợp đồng.");
        }

        // 3. Luôn bắt buộc vẽ lại chữ ký tay và đối chiếu với chữ ký mẫu ban đầu
        var matchResult = _signatureMatcher.Match(activeProfile.BaselineSignatureStrokesJson, request.Strokes);
        if (!matchResult.IsMatched)
        {
            throw new BadRequestException(matchResult.Reason);
        }
        double? handwrittenMatchScore = matchResult.SimilarityScore;

        var inProcessLock = InProcessContractLocks.GetOrAdd(request.TradeId, _ => new SemaphoreSlim(1, 1));
        await inProcessLock.WaitAsync(cancellationToken);
        try
        {
            await _unitOfWork.BeginTransactionAsync(cancellationToken);
            try
            {
                if (_unitOfWork.TransferProofReviews != null)
                {
                    await _unitOfWork.TransferProofReviews.TryAcquireTradeLockAsync(request.TradeId, cancellationToken);
                }

                var trade = await _unitOfWork.TradeTransactions.GetByIdAsync(request.TradeId, cancellationToken)
                    ?? throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng có ID '{request.TradeId}'.");

                if (trade.TradeTransactionStatus != TradeTransactionStatus.PendingSignature)
                {
                    throw new BadRequestException("Giao dịch không ở trạng thái chờ ký hợp đồng.");
                }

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

                if (trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == role))
                {
                    throw new BadRequestException("Bạn đã ký xác nhận hợp đồng này rồi.");
                }

                // 4. Lấy hoặc khởi tạo snapshot PDF gốc nguyên tử (SET NX trên Redis) để Bên Mua & Bên Bán luôn ký cùng 1 SHA-256 hash
                byte[] rawPdfBytes;
                string rawPdfHash;
                var existingSnapshot = _snapshotStore != null
                    ? await _snapshotStore.GetContractSnapshotAsync(trade.Id, cancellationToken)
                    : null;

                if (existingSnapshot != null && existingSnapshot.RawPdfBytes.Length > 0)
                {
                    rawPdfBytes = existingSnapshot.RawPdfBytes;
                    rawPdfHash = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();
                }
                else
                {
                    var candidateBytes = await _pdfContractService.GenerateRawPdfBytesAsync(trade.Id, isAutoEnforced: false, cancellationToken);
                    var candidateHash = Convert.ToHexString(SHA256.HashData(candidateBytes)).ToLowerInvariant();

                    if (_snapshotStore != null)
                    {
                        var nowUtc = DateTime.UtcNow;
                        var snapshotTtl = TimeSpan.FromHours(Math.Max(24, _deadlineSettings.SigningDeadlineHours + 24));
                        var canonicalSnapshot = await _snapshotStore.GetOrCreateContractSnapshotAsync(
                            new SmartCaContractPdfSnapshot(
                                TradeId: trade.Id,
                                RawPdfBytes: candidateBytes,
                                Sha256Hex: candidateHash,
                                CreatedAtUtc: nowUtc,
                                ExpiresAtUtc: nowUtc.Add(snapshotTtl)),
                            snapshotTtl,
                            cancellationToken);

                        rawPdfBytes = canonicalSnapshot.RawPdfBytes;
                        rawPdfHash = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();
                    }
                    else
                    {
                        rawPdfBytes = candidateBytes;
                        rawPdfHash = candidateHash;
                    }
                }

                // Đối chiếu hash của bên ký trước (nếu đã ký) để bảo đảm không bao giờ tồn tại 2 chữ ký khác hash
                var priorHashes = trade.TransferContract.DigitalSignatures
                    .Select(s => TryExtractSignedDocumentHash(s.AuditMetadataJson))
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (priorHashes.Any(h => !string.Equals(h, rawPdfHash, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new BadRequestException("Bản chụp PDF hợp đồng hiện tại không khớp với mã băm mà bên còn lại đã ký.");
                }

                // 5. Ký mật mã SHA-256 hash qua SoftHSMv2
                var signatureBase64 = await _mobileSigningService.SignDocumentHashAsync(
                    activeProfile.HsmKeyLabel,
                    rawPdfHash,
                    cancellationToken);

                var serializedStrokes = request.Strokes is { Count: > 0 }
                    ? _signatureMatcher.SerializeStrokes(request.Strokes)
                    : activeProfile.BaselineSignatureStrokesJson;

                var now = DateTime.UtcNow;
                var auditJson = JsonSerializer.Serialize(new
                {
                    TradeCode = trade.TradeTransactionCode,
                    UserId = request.UserId,
                    Role = role.ToString(),
                    SignedDocumentHash = rawPdfHash,
                    HsmKeyLabel = activeProfile.HsmKeyLabel,
                    SecurityProfileId = activeProfile.Id.ToString(),
                    PinVerified = true,
                    HandwrittenMatchScore = handwrittenMatchScore,
                    HandwrittenSignatureImageBase64 = request.SignatureImageBase64 ?? activeProfile.BaselineSignatureImageBase64,
                    HandwrittenStrokesJson = serializedStrokes,
                    Timestamp = now
                });

                var signature = new DigitalSignature
                {
                    Id = Guid.NewGuid(),
                    TransferContractId = trade.TransferContract.Id,
                    UserId = request.UserId,
                    SignatureRole = role,
                    AuthMethod = AuthMethodName,
                    IpAddress = request.IpAddress ?? "unknown",
                    UserAgent = request.UserAgent ?? "unknown",
                    OtpCodeHash = string.Empty,
                    OtpVerifiedAt = now,
                    SignedAt = now,
                    AuditMetadataJson = auditJson,
                    PublicKey = activeProfile.PublicKey,
                    CryptographicSignature = signatureBase64
                };

                await _unitOfWork.TradeTransactions.AddDigitalSignatureAsync(signature, cancellationToken);
                trade.TransferContract.DigitalSignatures.Add(signature);

                // 6. Kiểm tra đủ 2 bên ký và cùng một hash trước khi chuyển sang niêm phong PAdES
                var hasBuyer = trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.BUYER);
                var hasSeller = trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == SignatureRole.SELLER);
                var isFullySigned = hasBuyer && hasSeller;

                if (isFullySigned)
                {
                    var distinctPartyHashes = trade.TransferContract.DigitalSignatures
                        .Where(s => s.SignatureRole is SignatureRole.BUYER or SignatureRole.SELLER)
                        .Select(s => TryExtractSignedDocumentHash(s.AuditMetadataJson))
                        .Where(h => !string.IsNullOrWhiteSpace(h))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (distinctPartyHashes.Count > 1)
                    {
                        throw new BadRequestException("Bên Mua và Bên Bán không ký trên cùng một mã băm tài liệu PDF.");
                    }

                    _logger.LogInformation(
                        "[InAppSign] Cả Bên Mua và Bên Bán đã ký giao dịch {TradeCode} qua SoftHSMv2. Đẩy job niêm phong PAdES.",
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

                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                    await _unitOfWork.CommitTransactionAsync(cancellationToken);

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
                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                    await _unitOfWork.CommitTransactionAsync(cancellationToken);
                }

                var message = isFullySigned
                    ? "Cả 2 bên đã hoàn tất ký hợp đồng bằng chữ ký số In-App. Hệ thống đang niêm phong PDF PAdES X.509."
                    : $"Bạn ({role}) đã ký hợp đồng thành công. Đang chờ bên còn lại hoàn tất ký hợp đồng.";

                return new SignContractResultDto(
                    trade.Id,
                    trade.TradeTransactionCode,
                    role.ToString(),
                    now,
                    isFullySigned,
                    trade.TransferContract.ContractStatus.ToString(),
                    message);
            }
            catch
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                throw;
            }
        }
        finally
        {
            inProcessLock.Release();
        }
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
            // Ignore malformed audit JSON
        }

        return null;
    }
}
