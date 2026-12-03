using MediatR;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.Sim.Queries;

public class GetCategoryImportTemplateQueryHandler : IRequestHandler<GetCategoryImportTemplateQuery, byte[]>
{
    private readonly IExcelService _excelService;

    public GetCategoryImportTemplateQueryHandler(IExcelService excelService)
    {
        _excelService = excelService;
    }

    public async Task<byte[]> Handle(GetCategoryImportTemplateQuery request, CancellationToken cancellationToken)
    {
        var sampleRows = new List<CategoryExcelRow>
        {
            new() { CategoryCode = "TU_QUY", CategoryName = "Tứ Quý", Description = "SIM có 4 số giống nhau trong cụm", ValuationMultiplier = 4.0f, PatternRegex = @"^(\d)\1{3}$", MatchScope = nameof(SimCategoryMatchScope.ANY_BLOCK) },
            new() { CategoryCode = "NHAT_LOC_PHAT", CategoryName = "Nhất Lộc Phát (168)", Description = "Cụm đuôi 168 đại cát", ValuationMultiplier = 2.5f, PatternRegex = @"^168$", MatchScope = nameof(SimCategoryMatchScope.TAIL_BLOCK) }
        };
        return await _excelService.WriteExcelAsync(sampleRows, sheetName: "CategoriesTemplate", cancellationToken: cancellationToken);
    }
}
