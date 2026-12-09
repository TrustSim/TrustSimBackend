using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Application.Features.Sim.DTOs.Responses;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Sim.Commands;

/// <summary>
/// Cập nhật giá niêm yết cho số SIM bởi chính chủ sở hữu đang hoạt động hoặc Admin.
/// </summary>
public class UpdateSimPriceCommandHandler : IRequestHandler<UpdateSimPriceCommand, SimNumberDto>
{
    private readonly IUnitOfWork _unitOfWork;

    public UpdateSimPriceCommandHandler(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<SimNumberDto> Handle(UpdateSimPriceCommand request, CancellationToken cancellationToken)
    {
        if (request.Price <= 0m)
        {
            throw new BadRequestException("Giá niêm yết phải lớn hơn 0.");
        }

        var sim = await _unitOfWork.SimNumbers.GetByIdAsync(request.SimId, cancellationToken);
        if (sim == null)
        {
            throw new NotFoundException($"Không tìm thấy số SIM với ID '{request.SimId}'.");
        }

        if (!request.IsAdmin)
        {
            if (request.CurrentUserId == Guid.Empty)
            {
                throw new ForbiddenAccessException("Bạn không có quyền cập nhật giá niêm yết cho số SIM này.");
            }

            var activeOwnerships = await _unitOfWork.SimOwnerships.GetActiveOwnershipsBySimNumberIdAsync(sim.Id, cancellationToken);
            if (!activeOwnerships.Any(o => o.UserAccountId == request.CurrentUserId))
            {
                throw new ForbiddenAccessException("Bạn không có quyền cập nhật giá niêm yết cho số SIM không thuộc quyền sở hữu của mình.");
            }
        }

        if (sim.SimStatus is SimStatus.IN_AUCTION or SimStatus.TRANSFERRING or SimStatus.TRANSFERRED or SimStatus.SUSPENDED)
        {
            throw new BadRequestException($"Không thể cập nhật giá niêm yết khi số SIM đang ở trạng thái '{sim.SimStatus}'.");
        }

        if (_unitOfWork.Auctions != null
            && await _unitOfWork.Auctions.ExistsActiveAuctionForSimAsync(sim.Id, cancellationToken))
        {
            throw new BadRequestException("Không thể cập nhật giá niêm yết khi số SIM đang có phiên đấu giá hoạt động.");
        }

        if (_unitOfWork.TradeTransactions != null
            && await _unitOfWork.TradeTransactions.HasActiveTradeOrDisputeHoldForSimAsync(sim.Id, null, cancellationToken))
        {
            throw new BadRequestException("Không thể cập nhật giá niêm yết khi số SIM đang trong quá trình chuyển nhượng hoặc tranh chấp.");
        }

        sim.Price = request.Price;
        _unitOfWork.SimNumbers.Update(sim);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return new SimNumberDto
        {
            Id = sim.Id,
            PhoneNumber = sim.PhoneNumber,
            SimStatus = sim.SimStatus,
            Price = sim.Price,
            PhonePrefixId = sim.PhonePrefixId,
            PrefixValue = sim.PhonePrefix?.PrefixValue ?? string.Empty,
            CarrierName = sim.PhonePrefix?.SimCarrier?.CarrierName ?? string.Empty,
            CarrierLogo = sim.PhonePrefix?.SimCarrier?.LogoImg ?? string.Empty,
            FormatRhythmId = sim.FormatRhythmId,
            CategoryNames = sim.SimCategoryMappings
                .Where(m => m.SimCategory != null)
                .Select(m => m.SimCategory!.CategoryName)
                .ToList(),
            CreatedDate = sim.CreatedDate
        };
    }
}
