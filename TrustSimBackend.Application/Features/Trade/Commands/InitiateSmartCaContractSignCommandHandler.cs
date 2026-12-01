using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Commands;

/// <summary>
/// Handler khởi tạo giao dịch ký số hợp đồng chuyển nhượng SIM thông qua VNPT SmartCA (v1 App Confirm hoặc v2 SmartOTP).
/// </summary>
public class InitiateSmartCaContractSignCommandHandler : IRequestHandler<InitiateSmartCaContractSignCommand, InitiateSmartCaContractSignResultDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISmartCaService _smartCaService;
    private readonly ISmartCaSessionStore _sessionStore;
    private readonly IPdfContractService? _pdfContractService;
    private readonly IMediator? _mediator;
    private readonly TradeDeadlineSettings _deadlineSettings;
    private readonly ILogger<InitiateSmartCaContractSignCommandHandler> _logger;

    public InitiateSmartCaContractSignCommandHandler(
        IUnitOfWork unitOfWork,
        ISmartCaService smartCaService,
        ISmartCaSessionStore sessionStore,
        ILogger<InitiateSmartCaContractSignCommandHandler> logger,
        IPdfContractService? pdfContractService = null,
        IMediator? mediator = null,
        IOptions<TradeDeadlineSettings>? deadlineSettingsOptions = null)
    {
        _unitOfWork = unitOfWork;
        _smartCaService = smartCaService;
        _sessionStore = sessionStore;
        _logger = logger;
        _pdfContractService = pdfContractService;
        _mediator = mediator;
        _deadlineSettings = deadlineSettingsOptions?.Value ?? new TradeDeadlineSettings();
    }

    public async Task<InitiateSmartCaContractSignResultDto> Handle(
        InitiateSmartCaContractSignCommand request,
        CancellationToken cancellationToken)
    {
        var trade = await _unitOfWork.TradeTransactions.GetByIdAsync(request.TradeId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng có ID '{request.TradeId}'.");

        if (trade.TradeTransactionStatus != TradeTransactionStatus.PendingSignature)
        {
            throw new BadRequestException("Giao dịch không ở trạng thái chờ ký hợp đồng.");
        }

        var isBuyer = trade.BuyerId == request.UserId;
        var isSeller = trade.SellerId == request.UserId;

        if (!isBuyer && !isSeller)
        {
            throw new ForbiddenAccessException("Bạn không phải là Bên Mua hoặc Bên Bán của giao dịch này.");
        }

        var role = isBuyer ? SignatureRole.BUYER : SignatureRole.SELLER;
        var user = isBuyer ? trade.Buyer : trade.Seller;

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
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        if (trade.TransferContract.DigitalSignatures.Any(s => s.SignatureRole == role))
        {
            throw new BadRequestException("Bạn đã ký xác nhận hợp đồng này rồi.");
        }

        var citizenId = user?.UserProfile?.IdentityNumber?.Trim();
        if (!string.IsNullOrWhiteSpace(request.CitizenId) &&
            !string.Equals(request.CitizenId.Trim(), citizenId, StringComparison.Ordinal))
            throw new ForbiddenAccessException("CCCD ký số phải trùng thông tin định danh đã xác thực.");

        if (string.IsNullOrWhiteSpace(citizenId))
        {
            throw new BadRequestException("Tài khoản chưa có số CCCD xác thực eKYC để thực hiện ký số VNPT SmartCA.");
        }

        // 1. Lấy chứng thư số của người dùng từ VNPT SmartCA
        var certs = await _smartCaService.GetUserCertificatesAsync(citizenId, request.SerialNumber, cancellationToken);
        var selectedCert = certs?.FirstOrDefault(c =>
            (string.IsNullOrWhiteSpace(request.SerialNumber) ||
             string.Equals(c.SerialNumber, request.SerialNumber.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals(c.CertStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(c.CertStatus, "OPERATIONAL", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(c.CertStatus, "Đang hoạt động", StringComparison.OrdinalIgnoreCase)) &&
            (!c.ValidFrom.HasValue || c.ValidFrom.Value <= DateTime.UtcNow) &&
            (!c.ValidTo.HasValue || c.ValidTo.Value > DateTime.UtcNow));

        if (selectedCert == null || string.IsNullOrWhiteSpace(selectedCert.SerialNumber))
        {
            throw new ForbiddenAccessException($"Không tìm thấy chứng thư số VNPT SmartCA hợp lệ cho CCCD '{citizenId}'.");
        }

        if (string.IsNullOrWhiteSpace(selectedCert.CertDataBase64))
        {
            throw new ForbiddenAccessException("Chứng thư số VNPT SmartCA không có dữ liệu X.509 để xác minh chữ ký.");
        }

        // 2. Kiểm tra an toàn đối soát tên (Name Cross-Check) giữa thông tin eKYC tài khoản và chứng thư số SmartCA
        if (!string.IsNullOrWhiteSpace(user?.UserProfile?.FullName) && !string.IsNullOrWhiteSpace(selectedCert.CertSubject))
        {
            if (!IsNameSimilar(user.UserProfile.FullName, selectedCert.CertSubject))
            {
                _logger.LogWarning(
                    "[SmartCA Sign] Cảnh báo sai lệch chủ quyền: Họ tên tài khoản '{FullName}' không khớp với chứng thư số '{CertSubject}' (CCCD: {CitizenId}, Serial: {Serial})",
                    user.UserProfile.FullName, selectedCert.CertSubject, citizenId, selectedCert.SerialNumber);

                throw new BadRequestException(
                    $"Họ tên tài khoản ({user.UserProfile.FullName}) không trùng khớp với chủ sở hữu chứng thư số SmartCA ({selectedCert.CertSubject}). Vui lòng kiểm tra lại thông tin định danh.");
            }
        }

        // 3. Lấy hoặc khởi tạo bản chụp PDF hợp đồng gốc duy nhất theo cơ chế nguyên tử (SET NX)
        // để đảm bảo Bên Mua và Bên Bán dù khởi tạo đồng thời vẫn luôn ký cùng một mảng byte PDF & mã SHA-256.
        var canonicalSnapshot = await _sessionStore.GetContractSnapshotAsync(trade.Id, cancellationToken);
        if (canonicalSnapshot == null || canonicalSnapshot.RawPdfBytes.Length == 0)
        {
            if (_pdfContractService == null)
            {
                throw new BadRequestException("Dịch vụ tạo PDF hợp đồng chưa được cấu hình.");
            }

            var rawBytes = await _pdfContractService.GenerateRawPdfBytesAsync(trade.Id, isAutoEnforced: false, cancellationToken);
            if (rawBytes == null || rawBytes.Length == 0)
                throw new BadRequestException("Không thể tạo PDF hợp đồng để ký số.");

            var candidateHex = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
            var snapshotNow = DateTime.UtcNow;
            var snapshotTtl = TimeSpan.FromHours(Math.Max(24, _deadlineSettings.SigningDeadlineHours + 24));
            var candidateSnapshot = new SmartCaContractPdfSnapshot(
                TradeId: trade.Id,
                RawPdfBytes: rawBytes,
                Sha256Hex: candidateHex,
                CreatedAtUtc: snapshotNow,
                ExpiresAtUtc: snapshotNow.Add(snapshotTtl));

            canonicalSnapshot = await _sessionStore.GetOrCreateContractSnapshotAsync(
                candidateSnapshot,
                snapshotTtl,
                cancellationToken);
        }

        var dataToBeSignedHex = Convert.ToHexString(SHA256.HashData(canonicalSnapshot.RawPdfBytes)).ToLowerInvariant();
        if (!string.Equals(dataToBeSignedHex, canonicalSnapshot.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new BadRequestException("Bản chụp PDF hợp đồng gốc bị sai lệch tính toàn vẹn.");
        }

        var docId = $"HD-{trade.TradeTransactionCode}-{role}";
        var transactionId = $"TS_SCA_{Guid.NewGuid():N}";

        var signHashRequest = new SmartCaSignHashRequestDto(
            UserIdCitizenId: citizenId,
            SerialNumber: selectedCert.SerialNumber,
            TransactionId: transactionId,
            TransactionDesc: $"Ky hop dong chuyen nhuong SIM {trade.TradeTransactionCode} ({role})",
            DocId: docId,
            DataToBeSignedHex: dataToBeSignedHex,
            FileType: "pdf",
            SignType: "hash",
            UserPassword: request.UserPassword,
            Otp: request.Otp);

        var initResult = await _smartCaService.InitiateSignHashAsync(signHashRequest, cancellationToken);
        var tranCode = !string.IsNullOrWhiteSpace(initResult.TranCode)
            ? initResult.TranCode
            : initResult.TransactionId;

        var now = DateTime.UtcNow;
        var expiredInSeconds = Math.Clamp(initResult.ExpiredIn ?? 300, 30, 3600);
        var sessionTtl = TimeSpan.FromSeconds(expiredInSeconds);

        var pendingSession = new SmartCaPendingContractSession(
            TradeId: trade.Id,
            UserId: request.UserId,
            Role: role,
            CitizenId: citizenId,
            SerialNumber: selectedCert.SerialNumber,
            CertificateDataBase64: selectedCert.CertDataBase64,
            TransactionId: initResult.TransactionId,
            TranCode: tranCode,
            DocId: docId,
            DataToBeSignedHex: dataToBeSignedHex,
            IpAddress: request.IpAddress ?? "unknown",
            UserAgent: request.UserAgent ?? "unknown",
            CreatedAt: now,
            ExpiresAtUtc: now.Add(sessionTtl));

        await _sessionStore.SaveAsync(pendingSession, sessionTtl, cancellationToken);

        _logger.LogInformation(
            "[SmartCA Sign] Đã khởi tạo giao dịch ký số hợp đồng {TradeCode} cho {Role} (CCCD: {CitizenId}, Serial: {Serial}, TranCode: {TranCode})",
            trade.TradeTransactionCode, role, citizenId, selectedCert.SerialNumber, tranCode);

        // Nếu là luồng SmartCA Tích hợp (v2) có trả về SAD và có đầy đủ Password + OTP -> Tự động gọi v2/signatures/confirm
        if (!string.IsNullOrWhiteSpace(initResult.Sad)
            && !string.IsNullOrWhiteSpace(request.UserPassword))
        {
            var confirmStatus = await _smartCaService.ConfirmIntegratedSignAsync(
                citizenId,
                request.UserPassword,
                initResult.TransactionId,
                initResult.Sad,
                cancellationToken);

            var sigValue = confirmStatus.Signatures.FirstOrDefault()?.SignatureValueBase64;
            if (confirmStatus.IsCompleted && !string.IsNullOrWhiteSpace(sigValue) && _mediator != null)
            {
                var completedDto = await _mediator.Send(new CompleteSmartCaContractSignCommand(
                    TranCodeOrTransactionId: tranCode,
                    TradeId: trade.Id,
                    UserId: request.UserId,
                    SerialNumber: selectedCert.SerialNumber,
                    WebhookSignatureValueBase64: sigValue,
                    WebhookDocId: docId,
                    WebhookStatusCode: 200,
                    IpAddress: request.IpAddress,
                    UserAgent: request.UserAgent), cancellationToken);

                return new InitiateSmartCaContractSignResultDto(
                    TradeId: trade.Id,
                    TradeTransactionCode: trade.TradeTransactionCode,
                    SignatureRole: role.ToString(),
                    TransactionId: initResult.TransactionId,
                    TranCode: tranCode,
                    DocId: docId,
                    DataToBeSignedHex: dataToBeSignedHex,
                    SerialNumber: selectedCert.SerialNumber,
                    StatusMessage: completedDto.Message,
                    ExpiredInSeconds: initResult.ExpiredIn ?? 300,
                    IsCompletedImmediately: true,
                    CompletedSignResult: completedDto);
            }
        }

        return new InitiateSmartCaContractSignResultDto(
            TradeId: trade.Id,
            TradeTransactionCode: trade.TradeTransactionCode,
            SignatureRole: role.ToString(),
            TransactionId: initResult.TransactionId,
            TranCode: tranCode,
            DocId: docId,
            DataToBeSignedHex: dataToBeSignedHex,
            SerialNumber: selectedCert.SerialNumber,
            StatusMessage: initResult.Message,
            ExpiredInSeconds: initResult.ExpiredIn ?? 300,
            IsCompletedImmediately: false,
            CompletedSignResult: null);
    }

    private static bool IsNameSimilar(string fullName, string certSubject)
    {
        if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(certSubject))
        {
            return true;
        }

        var normSubject = NormalizeVietnamese(certSubject);
        var normName = NormalizeVietnamese(fullName);

        // Chấp nhận nếu là chứng thư sandbox giả lập
        if (normSubject.Contains("thue bao smartca"))
        {
            return true;
        }

        var cnPart = ExtractCommonName(certSubject);
        var normCn = !string.IsNullOrWhiteSpace(cnPart) ? NormalizeVietnamese(cnPart) : normSubject;

        // Trùng khớp hoàn toàn chuỗi họ tên
        if (normCn.Contains(normName) || normName.Contains(normCn))
        {
            return true;
        }

        var nameTokens = normName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cnTokens = normCn.Split(new[] { ' ', ',', '.', '/', '-', '_', '=', ':' }, StringSplitOptions.RemoveEmptyEntries);

        if (nameTokens.Length == 0 || cnTokens.Length == 0)
        {
            return true;
        }

        var significantTokens = nameTokens.Where(t => t.Length >= 2).ToList();
        if (significantTokens.Count == 0)
        {
            return nameTokens.Any(t => cnTokens.Contains(t, StringComparer.OrdinalIgnoreCase));
        }

        return significantTokens.Any(t => cnTokens.Contains(t, StringComparer.OrdinalIgnoreCase));
    }

    private static string ExtractCommonName(string certSubject)
    {
        if (string.IsNullOrWhiteSpace(certSubject)) return string.Empty;

        var match = Regex.Match(certSubject, @"(?i)(?:^|,\s*)CN\s*=\s*([^,]+)");
        return match.Success && match.Groups.Count > 1
            ? match.Groups[1].Value.Trim()
            : certSubject.Trim();
    }

    private static string NormalizeVietnamese(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var normalizedString = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalizedString.Length);
        foreach (var c in normalizedString)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString()
            .Normalize(NormalizationForm.FormC)
            .Replace('đ', 'd')
            .Replace('Đ', 'D')
            .ToLowerInvariant()
            .Trim();
    }
}
