using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.Helpers;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Ai.Commands;

public class ApplyValuationPriceCommandHandler : IRequestHandler<ApplyValuationPriceCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISimFeatureExtractor _featureExtractor;

    public ApplyValuationPriceCommandHandler(
        IUnitOfWork unitOfWork,
        ISimFeatureExtractor featureExtractor)
    {
        _unitOfWork = unitOfWork;
        _featureExtractor = featureExtractor;
    }

    public async Task<bool> Handle(ApplyValuationPriceCommand request, CancellationToken cancellationToken)
    {
        var valuation = await _unitOfWork.SimValuations.GetByIdAsync(request.ValuationId, cancellationToken);
        if (valuation == null)
        {
            throw new NotFoundException($"Không tìm thấy bản ghi định giá ID {request.ValuationId}");
        }

        var simNumber = await _unitOfWork.SimNumbers.GetByIdAsync(valuation.SimNumberId, cancellationToken);
        if (simNumber == null)
        {
            throw new NotFoundException($"Không tìm thấy số SIM tương ứng ID {valuation.SimNumberId}");
        }

        if (!request.IsAdmin)
        {
            if (request.CurrentUserId == Guid.Empty)
            {
                throw new ForbiddenAccessException("Bạn không có quyền áp dụng mức giá định giá cho số SIM này.");
            }

            var activeOwnerships = await _unitOfWork.SimOwnerships.GetActiveOwnershipsBySimNumberIdAsync(simNumber.Id, cancellationToken);
            if (!activeOwnerships.Any(o => o.UserAccountId == request.CurrentUserId))
            {
                throw new ForbiddenAccessException("Bạn không có quyền áp dụng mức giá AI cho số SIM không thuộc quyền sở hữu của mình.");
            }
        }

        if (simNumber.SimStatus is SimStatus.IN_AUCTION or SimStatus.TRANSFERRING or SimStatus.TRANSFERRED or SimStatus.SUSPENDED)
        {
            throw new BadRequestException($"Không thể áp dụng mức giá định giá khi số SIM đang ở trạng thái '{simNumber.SimStatus}'.");
        }

        if (_unitOfWork.Auctions != null
            && await _unitOfWork.Auctions.ExistsActiveAuctionForSimAsync(simNumber.Id, cancellationToken))
        {
            throw new BadRequestException("Không thể áp dụng mức giá định giá khi số SIM đang có phiên đấu giá hoạt động.");
        }

        if (_unitOfWork.TradeTransactions != null
            && await _unitOfWork.TradeTransactions.HasActiveTradeOrDisputeHoldForSimAsync(simNumber.Id, null, cancellationToken))
        {
            throw new BadRequestException("Không thể áp dụng mức giá định giá khi số SIM đang trong quá trình chuyển nhượng hoặc tranh chấp.");
        }

        // 1. Cập nhật mức giá được AI đề xuất vào SimNumber
        simNumber.Price = valuation.SuggestedPrice;
        valuation.AppliedToSim = true;

        // 2. Bóc tách đặc trưng và đồng bộ nhịp tối ưu + các bản ghi sim_category_mappings
        var carrierName = simNumber.PhonePrefix?.SimCarrier?.CarrierName;
        var prefixScore = simNumber.PhonePrefix?.PrefixReputationScore ?? 1.0f;
        var features = _featureExtractor.ExtractFeatures(simNumber.PhoneNumber, carrierName, prefixScore);

        await SimValuationSyncHelper.SyncOptimalRhythmAndCategoriesAsync(_unitOfWork, simNumber, features, cancellationToken);
        _unitOfWork.SimValuations.Update(valuation);

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}
