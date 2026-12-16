using MediatR;

namespace TrustSimBackend.Application.Features.Financial.DTOs.Requests;

/// <summary>
/// Lệnh Admin khóa toàn phần (LOCKED) hoặc mở khóa ví người dùng.
/// </summary>
public record AdminLockWalletCommand(
    Guid WalletId,
    bool Lock,
    string Reason,
    bool AlsoLockUserAccount,
    Guid AdminId,
    bool AlsoUnlockUserAccount = true) : IRequest<bool>;
