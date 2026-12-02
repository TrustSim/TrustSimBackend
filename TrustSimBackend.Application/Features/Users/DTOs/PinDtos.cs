using MediatR;

namespace TrustSimBackend.Application.Features.Users.DTOs;

public sealed record SetupPinRequest(string Pin);

public sealed record ChangePinRequest(string OldPin, string NewPin);

public sealed record VerifyPinRequest(string Pin);

public sealed record PinStatusDto(
    bool HasPin,
    DateTime? PinUpdatedAt,
    bool IsLocked,
    DateTime? LockedUntilUtc);

public sealed record SetupPinCommand(Guid UserId, string Pin) : IRequest<PinStatusDto>;

public sealed record ChangePinCommand(Guid UserId, string OldPin, string NewPin) : IRequest<PinStatusDto>;

public sealed record VerifyPinCommand(Guid UserId, string Pin) : IRequest<bool>;

public sealed record GetPinStatusQuery(Guid UserId) : IRequest<PinStatusDto>;
