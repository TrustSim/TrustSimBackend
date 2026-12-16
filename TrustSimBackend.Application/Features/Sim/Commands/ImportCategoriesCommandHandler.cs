using MediatR;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Application.Features.Sim.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Sim.Commands;

public class ImportCategoriesCommandHandler : IRequestHandler<ImportCategoriesCommand, ImportResult<SimCategoryDto>>
{
    private readonly IBulkDataService _bulkDataService;
    private readonly IExcelService _excelService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly UploadLimitSettings _uploadLimits;

    public ImportCategoriesCommandHandler(
        IBulkDataService bulkDataService,
        IExcelService excelService,
        IUnitOfWork unitOfWork,
        IOptions<UploadLimitSettings> uploadLimitsOptions)
    {
        _bulkDataService = bulkDataService;
        _excelService = excelService;
        _unitOfWork = unitOfWork;
        _uploadLimits = uploadLimitsOptions.Value;
    }

    public async Task<ImportResult<SimCategoryDto>> Handle(ImportCategoriesCommand request, CancellationToken cancellationToken)
    {
        if (request.File == null || request.File.Length == 0) throw new BadRequestException("File tải lên trống.");
        if (request.File.Length > _uploadLimits.CatalogImportMaxFileBytes) throw new BadRequestException($"Kích thước tệp import vượt quá giới hạn {Math.Round(_uploadLimits.CatalogImportMaxFileBytes / (1024d * 1024d), 2)}MB.");
        var ext = Path.GetExtension(request.File.FileName)?.ToLowerInvariant();
        if (!string.IsNullOrEmpty(ext) && ext != ".xlsx") throw new BadRequestException("Hệ thống chỉ hỗ trợ định dạng file Excel (.xlsx).");

        using var stream = request.File.OpenReadStream();
        var rows = await _excelService.ReadExcelAsync<CategoryExcelRow>(stream, cancellationToken: cancellationToken);

        var result = new ImportResult<SimCategoryDto> { TotalRows = rows.Count };
        var entities = new List<SimCategory>();
        var dtos = new List<SimCategoryDto>();
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int idx = 1;

        foreach (var r in rows)
        {
            idx++;
            if (string.IsNullOrWhiteSpace(r.CategoryName) || string.IsNullOrWhiteSpace(r.CategoryCode))
            {
                result.Errors.Add(new ImportRowError { RowIndex = idx, FieldName = "CategoryCode", ErrorMessage = "Tên thể loại và mã thể loại không được để trống." });
                result.FailedCount++;
                continue;
            }

            var code = r.CategoryCode.Trim().ToUpperInvariant();
            if (!seenCodes.Add(code) || await _unitOfWork.SimCategories.ExistsByCodeAsync(code, cancellationToken: cancellationToken))
            {
                result.Errors.Add(new ImportRowError { RowIndex = idx, FieldName = "CategoryCode", ErrorMessage = $"Mã thể loại '{code}' đã tồn tại." });
                result.FailedCount++;
                continue;
            }

            if (!SimCategoryPatternHelper.TryValidateRegex(r.PatternRegex, out var regexError))
            {
                result.Errors.Add(new ImportRowError { RowIndex = idx, FieldName = "PatternRegex", ErrorMessage = regexError ?? "Biểu thức PatternRegex không hợp lệ." });
                result.FailedCount++;
                continue;
            }

            var matchScope = SimCategoryMatchScope.ANY_BLOCK;
            if (!string.IsNullOrWhiteSpace(r.MatchScope) &&
                !Enum.TryParse<SimCategoryMatchScope>(r.MatchScope.Trim(), ignoreCase: true, out matchScope))
            {
                result.Errors.Add(new ImportRowError { RowIndex = idx, FieldName = "MatchScope", ErrorMessage = $"Phạm vi MatchScope '{r.MatchScope}' không hợp lệ." });
                result.FailedCount++;
                continue;
            }

            var cat = new SimCategory
            {
                Id = Guid.NewGuid(),
                CategoryCode = code,
                CategoryName = r.CategoryName.Trim(),
                Description = r.Description?.Trim() ?? string.Empty,
                ValuationMultiplier = r.ValuationMultiplier > 0 ? r.ValuationMultiplier : 1.0f,
                PatternRegex = string.IsNullOrWhiteSpace(r.PatternRegex) ? null : r.PatternRegex.Trim(),
                MatchScope = matchScope,
                CreatedDate = DateTime.UtcNow
            };
            entities.Add(cat);
            dtos.Add(new SimCategoryDto
            {
                Id = cat.Id,
                CategoryCode = cat.CategoryCode,
                CategoryName = cat.CategoryName,
                Description = cat.Description,
                ValuationMultiplier = cat.ValuationMultiplier,
                PatternRegex = cat.PatternRegex,
                MatchScope = cat.MatchScope,
                IsActive = cat.IsActive
            });
        }

        if (entities.Any())
        {
            await _bulkDataService.BulkInsertAsync(entities, cancellationToken: cancellationToken);
            SimCategoryPatternHelper.InvalidateCatalogCache();
        }
        result.SuccessCount = dtos.Count;
        result.SuccessItems = dtos;
        return result;
    }
}
