using MediatR;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.Sim.DTOs.Requests;

public record UpdateCategoryCommand(
    Guid Id = default,
    string CategoryName = "",
    string? Description = null,
    float ValuationMultiplier = 1.0f,
    string? PatternRegex = null,
    SimCategoryMatchScope? MatchScope = null
) : IRequest<Responses.SimCategoryDto>;
