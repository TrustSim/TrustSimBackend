using MediatR;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;

namespace TrustSimBackend.Application.Features.Trade.DTOs.Requests;

public sealed record InAppSignContractRequest(
    string Pin,
    string? SignatureImageBase64 = null,
    IReadOnlyList<IReadOnlyList<SignaturePointDto>>? Strokes = null);

public sealed record SignContractInAppCommand(
    Guid TradeId,
    Guid UserId,
    string Pin,
    string? SignatureImageBase64,
    IReadOnlyList<IReadOnlyList<SignaturePointDto>>? Strokes,
    string? IpAddress,
    string? UserAgent) : IRequest<SignContractResultDto>;
