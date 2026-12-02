using MediatR;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.Application.Features.Users.DTOs;

public sealed record UserDigitalSignatureDto(
    Guid Id,
    string SignatureName,
    bool IsActive,
    string Status,
    string? HsmKeyLabel,
    string KeyAlgorithm,
    string PublicKey,
    bool RequireHandwrittenMatch,
    bool HasBaselineSignature,
    string? BaselineSignatureImageBase64,
    DateTime CreatedAt);

public sealed record SigningEligibilityDto(
    bool HasPin,
    bool HasActiveSignature,
    bool CanParticipateInAuction,
    Guid? ActiveSignatureId,
    string? ActiveSignatureName,
    bool RequireHandwrittenMatch);

public sealed record CreateUserSignatureRequest(
    string SignatureName,
    string Pin,
    bool ActivateImmediately = true,
    bool RequireHandwrittenMatch = false,
    string? BaselineSignatureImageBase64 = null,
    IReadOnlyList<IReadOnlyList<SignaturePointDto>>? BaselineStrokes = null);

public sealed record UpdateUserSignatureRequest(
    string SignatureName,
    string Pin,
    bool RequireHandwrittenMatch = false,
    string? BaselineSignatureImageBase64 = null,
    IReadOnlyList<IReadOnlyList<SignaturePointDto>>? BaselineStrokes = null);

public sealed record PinActionRequest(string Pin);

public sealed record GetMySignaturesQuery(Guid UserId) : IRequest<IReadOnlyList<UserDigitalSignatureDto>>;

public sealed record GetMySigningEligibilityQuery(Guid UserId) : IRequest<SigningEligibilityDto>;

public sealed record CreateUserSignatureCommand(
    Guid UserId,
    string SignatureName,
    string Pin,
    bool ActivateImmediately,
    bool RequireHandwrittenMatch,
    string? BaselineSignatureImageBase64,
    IReadOnlyList<IReadOnlyList<SignaturePointDto>>? BaselineStrokes) : IRequest<UserDigitalSignatureDto>;

public sealed record UpdateUserSignatureCommand(
    Guid UserId,
    Guid SignatureId,
    string SignatureName,
    string Pin,
    bool RequireHandwrittenMatch,
    string? BaselineSignatureImageBase64,
    IReadOnlyList<IReadOnlyList<SignaturePointDto>>? BaselineStrokes) : IRequest<UserDigitalSignatureDto>;

public sealed record ActivateUserSignatureCommand(Guid UserId, Guid SignatureId, string Pin) : IRequest<UserDigitalSignatureDto>;

public sealed record DeleteUserSignatureCommand(Guid UserId, Guid SignatureId, string Pin) : IRequest<bool>;
