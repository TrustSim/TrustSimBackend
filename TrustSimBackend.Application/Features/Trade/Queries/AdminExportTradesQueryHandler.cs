using MediatR;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Queries;

public class AdminExportTradesQueryHandler : IRequestHandler<AdminExportTradesQuery, byte[]>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IExcelService _excelService;
    private readonly QueryLimitSettings _queryLimits;

    public AdminExportTradesQueryHandler(
        IUnitOfWork unitOfWork,
        IExcelService excelService,
        IOptions<QueryLimitSettings> queryLimitsOptions)
    {
        _unitOfWork = unitOfWork;
        _excelService = excelService;
        _queryLimits = queryLimitsOptions.Value;
    }

    public async Task<byte[]> Handle(AdminExportTradesQuery request, CancellationToken cancellationToken)
    {
        var exportFilter = request.Filter ?? new AdminTradeQueryFilter();
        exportFilter.PageIndex = 1;
        exportFilter.PageSize = _queryLimits.AdminTradeExportMaxPageSize;

        var (items, _) = await _unitOfWork.TradeTransactions.GetPagedAsync(
            exportFilter,
            cancellationToken: cancellationToken);

        var rows = items.Select(t => new TradeExcelExportRow
        {
            TransactionId = t.Id.ToString(),
            SimNumber = t.SimNumber?.PhoneNumber ?? string.Empty,
            BuyerName = t.Buyer?.UserProfile?.FullName ?? t.Buyer?.UserName ?? string.Empty,
            SellerName = t.Seller?.UserProfile?.FullName ?? t.Seller?.UserName ?? string.Empty,
            Price = t.Escrow?.EscrowAmount ?? 0m,
            DepositAmount = t.Escrow?.EscrowAmount ?? 0m,
            Status = t.TradeTransactionStatus.ToString(),
            CreatedDate = t.CreatedDate.ToString("yyyy-MM-dd HH:mm:ss")
        }).ToList();

        return await _excelService.WriteExcelAsync(rows, sheetName: "Trades", cancellationToken: cancellationToken);
    }
}
