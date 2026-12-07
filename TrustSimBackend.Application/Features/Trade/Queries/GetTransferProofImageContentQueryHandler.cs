using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Queries;

public record TransferProofImageContentDto(byte[] Content, string ContentType, string FileName);

public record GetTransferProofImageContentQuery(
    Guid TransferProofId,
    Guid ImageId,
    Guid UserId,
    bool IsStaff,
    bool IsConsultant = false) : IRequest<TransferProofImageContentDto>;

public class GetTransferProofImageContentQueryHandler
    : IRequestHandler<GetTransferProofImageContentQuery, TransferProofImageContentDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICloudStorageService _cloudStorageService;

    public GetTransferProofImageContentQueryHandler(
        IUnitOfWork unitOfWork,
        ICloudStorageService cloudStorageService)
    {
        _unitOfWork = unitOfWork;
        _cloudStorageService = cloudStorageService;
    }

    public async Task<TransferProofImageContentDto> Handle(
        GetTransferProofImageContentQuery request,
        CancellationToken cancellationToken)
    {
        if (request.UserId == Guid.Empty)
            throw new UnauthorizedException("Vui lòng đăng nhập.");

        var proof = await _unitOfWork.TradeTransactions.GetTransferProofByIdAsync(request.TransferProofId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy bộ bằng chứng.");

        var isAdmin = request.IsStaff && !request.IsConsultant;
        if (!isAdmin)
        {
            var tradeId = proof.SimTransfer?.TradeTransactionId ?? Guid.Empty;
            var trade = tradeId != Guid.Empty
                ? await _unitOfWork.TradeTransactions.GetByIdAsync(tradeId, cancellationToken)
                : null;
            var isParty = trade != null && (trade.SellerId == request.UserId || trade.BuyerId == request.UserId);

            if (request.IsConsultant)
            {
                var isAssignedToAuction = proof.Auction?.AssignedProofReviewerId.HasValue == true
                    ? proof.Auction.AssignedProofReviewerId.Value == request.UserId
                    : proof.AssignedToUserId == request.UserId;

                if (!isParty && !isAssignedToAuction)
                {
                    throw new ForbiddenAccessException("Bạn cần nhận duyệt (Claim) phiên đấu giá này trước khi xem ảnh bằng chứng.");
                }
            }
            else if (!isParty)
            {
                throw new ForbiddenAccessException("Bạn không có quyền xem ảnh bằng chứng này.");
            }
        }

        var image = proof.Images.FirstOrDefault(i => i.Id == request.ImageId)
            ?? throw new NotFoundException("Không tìm thấy ảnh bằng chứng.");

        var file = await _cloudStorageService.GetFileAsync(image.ImageUrl, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tệp ảnh bằng chứng trên bộ nhớ.");

        var contentType = string.IsNullOrWhiteSpace(image.ContentType) ? file.ContentType : image.ContentType;
        var fileName = string.IsNullOrWhiteSpace(image.FileName) ? $"{image.Id:N}.jpg" : image.FileName;
        return new TransferProofImageContentDto(file.Content, contentType, fileName);
    }
}
