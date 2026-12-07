using MediatR;
using TrustSimBackend.Application.Features.Sim.DTOs.Responses;

namespace TrustSimBackend.Application.Features.Sim.DTOs.Requests;

public record UpdateSimPriceRequest(decimal Price);

public record UpdateSimPriceCommand(
    Guid SimId,
    decimal Price,
    Guid CurrentUserId,
    bool IsAdmin = false
) : IRequest<SimNumberDto>;
