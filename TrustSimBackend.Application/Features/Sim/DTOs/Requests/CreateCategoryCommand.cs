using MediatR;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.Sim.DTOs.Requests;

public record CreateCategoryCommand(
    string CategoryCode,
    string CategoryName,
    string? Description = null,
    float ValuationMultiplier = 1.0f,
    string? PatternRegex = null,
    SimCategoryMatchScope MatchScope = SimCategoryMatchScope.ANY_BLOCK
) : IRequest<Responses.SimCategoryDto>;
