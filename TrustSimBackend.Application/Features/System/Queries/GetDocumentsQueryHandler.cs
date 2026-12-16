using MediatR;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.System.DTOs.Requests;
using TrustSimBackend.Application.Features.System.DTOs.Responses;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.System.Queries;

public class GetDocumentsQueryHandler : IRequestHandler<GetDocumentsQuery, PagedResult<DocumentDto>>
{
    private readonly IUnitOfWork _unitOfWork;

    public GetDocumentsQueryHandler(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<PagedResult<DocumentDto>> Handle(GetDocumentsQuery request, CancellationToken cancellationToken)
    {
        var effectiveFilter = request.Filter;
        if (!request.IncludeInternalDetails)
        {
            effectiveFilter = new DocumentQueryFilter
            {
                PageIndex = request.Filter.PageIndex,
                PageSize = request.Filter.PageSize,
                Keyword = request.Filter.Keyword,
                SortBy = request.Filter.SortBy,
                SortOrder = request.Filter.SortOrder,
                FromDate = request.Filter.FromDate,
                ToDate = request.Filter.ToDate,
                DocumentType = request.Filter.DocumentType,
                ActiveOnly = true,
                Status = DocumentStatus.INDEXED
            };
        }

        var (docs, totalCount) = await _unitOfWork.Documents.GetPagedAsync(effectiveFilter, cancellationToken);
        var dtos = docs.Select(d => DocumentDto.FromEntity(d, request.IncludeInternalDetails)).ToList();

        return new PagedResult<DocumentDto>(dtos, totalCount, effectiveFilter.PageIndex, effectiveFilter.PageSize);
    }
}
