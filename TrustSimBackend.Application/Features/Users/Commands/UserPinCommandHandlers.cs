using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Users.DTOs;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Users.Commands;

public sealed class UserPinCommandHandlers :
    IRequestHandler<SetupPinCommand, PinStatusDto>,
    IRequestHandler<ChangePinCommand, PinStatusDto>,
    IRequestHandler<VerifyPinCommand, bool>,
    IRequestHandler<GetPinStatusQuery, PinStatusDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IUserPinService _pinService;

    public UserPinCommandHandlers(IUnitOfWork unitOfWork, IUserPinService pinService)
    {
        _unitOfWork = unitOfWork;
        _pinService = pinService;
    }

    public async Task<PinStatusDto> Handle(SetupPinCommand request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        if (!string.IsNullOrWhiteSpace(user.TransactionPinHash))
        {
            throw new BadRequestException("Tài khoản đã thiết lập mã PIN. Vui lòng sử dụng chức năng đổi mã PIN.");
        }

        user.TransactionPinHash = _pinService.HashPin(request.Pin);
        user.PinUpdatedAt = DateTime.UtcNow;
        user.PinFailedAttempts = 0;
        user.PinLockedUntil = null;

        _unitOfWork.Users.Update(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return MapStatus(user);
    }

    public async Task<PinStatusDto> Handle(ChangePinCommand request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        await _pinService.VerifyAndEnforcePinAsync(user, request.OldPin, cancellationToken);

        if (string.Equals(request.OldPin.Trim(), request.NewPin.Trim(), StringComparison.Ordinal))
        {
            throw new BadRequestException("Mã PIN mới không được trùng với mã PIN hiện tại.");
        }

        user.TransactionPinHash = _pinService.HashPin(request.NewPin);
        user.PinUpdatedAt = DateTime.UtcNow;
        user.PinFailedAttempts = 0;
        user.PinLockedUntil = null;

        _unitOfWork.Users.Update(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return MapStatus(user);
    }

    public async Task<bool> Handle(VerifyPinCommand request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        await _pinService.VerifyAndEnforcePinAsync(user, request.Pin, cancellationToken);
        return true;
    }

    public async Task<PinStatusDto> Handle(GetPinStatusQuery request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        return MapStatus(user);
    }

    private static PinStatusDto MapStatus(Domain.Entities.Identity.UserAccount user)
    {
        var isLocked = user.PinLockedUntil.HasValue && user.PinLockedUntil.Value > DateTime.UtcNow;
        return new PinStatusDto(
            HasPin: !string.IsNullOrWhiteSpace(user.TransactionPinHash),
            PinUpdatedAt: user.PinUpdatedAt,
            IsLocked: isLocked,
            LockedUntilUtc: isLocked ? user.PinLockedUntil : null);
    }
}
