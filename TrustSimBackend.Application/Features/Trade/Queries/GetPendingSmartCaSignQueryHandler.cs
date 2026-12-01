using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Queries;

/// <summary>
/// Khôi phục thông tin phiên ký số VNPT SmartCA đang chờ xác nhận của người dùng cho một giao dịch hợp đồng.
/// </summary>
public class GetPendingSmartCaSignQueryHandler
    : IRequestHandler<GetPendingSmartCaSignQuery, InitiateSmartCaContractSignResultDto?>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISmartCaSessionStore _sessionStore;

    public GetPendingSmartCaSignQueryHandler(
        IUnitOfWork unitOfWork,
        ISmartCaSessionStore sessionStore)
    {
        _unitOfWork = unitOfWork;
        _sessionStore = sessionStore;
    }

    public async Task<InitiateSmartCaContractSignResultDto?> Handle(
        GetPendingSmartCaSignQuery request,
        CancellationToken cancellationToken)
    {
        var trade = await _unitOfWork.TradeTransactions.GetByIdAsync(request.TradeId, cancellationToken)
            ?? throw new NotFoundException($"Không tìm thấy giao dịch chuyển nhượng có ID '{request.TradeId}'.");

        var isBuyer = trade.BuyerId == request.UserId;
        var isSeller = trade.SellerId == request.UserId;
        if (!isBuyer && !isSeller)
        {
            throw new ForbiddenAccessException("Bạn không phải là Bên Mua hoặc Bên Bán của giao dịch này.");
        }

        if (trade.TradeTransactionStatus != TradeTransactionStatus.PendingSignature)
        {
            return null;
        }

        var role = isBuyer ? SignatureRole.BUYER : SignatureRole.SELLER;
        if (trade.TransferContract?.DigitalSignatures.Any(s => s.SignatureRole == role) == true)
        {
            return null;
        }

        var session = await _sessionStore.GetLatestForUserAsync(request.TradeId, request.UserId, cancellationToken);
        if (session == null)
        {
            return null;
        }

        var remainingSeconds = (int)Math.Floor((session.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds);
        if (remainingSeconds <= 0)
        {
            return null;
        }

        return new InitiateSmartCaContractSignResultDto(
            TradeId: trade.Id,
            TradeTransactionCode: trade.TradeTransactionCode,
            SignatureRole: session.Role.ToString(),
            TransactionId: session.TransactionId,
            TranCode: session.TranCode,
            DocId: session.DocId,
            DataToBeSignedHex: session.DataToBeSignedHex,
            SerialNumber: session.SerialNumber,
            StatusMessage: "sig_wait_for_user_confirm",
            ExpiredInSeconds: remainingSeconds,
            IsCompletedImmediately: false,
            CompletedSignResult: null);
    }
}
