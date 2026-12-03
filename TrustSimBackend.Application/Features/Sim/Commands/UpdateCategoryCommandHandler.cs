using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Application.Features.Sim.DTOs.Responses;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Sim.Commands;

public class UpdateCategoryCommandHandler : IRequestHandler<UpdateCategoryCommand, SimCategoryDto>
{
    private readonly IUnitOfWork _unitOfWork;

    public UpdateCategoryCommandHandler(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<SimCategoryDto> Handle(UpdateCategoryCommand request, CancellationToken cancellationToken)
    {
        var category = await _unitOfWork.SimCategories.GetByIdAsync(request.Id, cancellationToken);
        if (category == null)
        {
            throw new NotFoundException($"Không tìm thấy thể loại SIM với ID '{request.Id}'.");
        }

        category.CategoryName = request.CategoryName.Trim();
        if (request.Description != null)
        {
            category.Description = request.Description.Trim();
        }
        category.ValuationMultiplier = request.ValuationMultiplier > 0 ? request.ValuationMultiplier : 1.0f;

        if (request.PatternRegex != null)
        {
            category.PatternRegex = string.IsNullOrWhiteSpace(request.PatternRegex) ? null : request.PatternRegex.Trim();
        }
        if (request.MatchScope.HasValue)
        {
            category.MatchScope = request.MatchScope.Value;
        }

        _unitOfWork.SimCategories.Update(category);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        SimCategoryPatternHelper.InvalidateCatalogCache();

        return new SimCategoryDto
        {
            Id = category.Id,
            CategoryCode = category.CategoryCode,
            CategoryName = category.CategoryName,
            Description = category.Description,
            ValuationMultiplier = category.ValuationMultiplier,
            PatternRegex = category.PatternRegex,
            MatchScope = category.MatchScope,
            IsActive = category.IsActive
        };
    }
}
