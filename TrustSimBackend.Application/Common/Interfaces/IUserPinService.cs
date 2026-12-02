using TrustSimBackend.Domain.Entities.Identity;

namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Dịch vụ băm, xác thực và chống dò mã PIN 6 số (không lưu bản rõ).
/// </summary>
public interface IUserPinService
{
    bool IsValidPinFormat(string? pin);
    string HashPin(string pin);
    bool VerifyPinHash(string pin, string storedHash);
    Task VerifyAndEnforcePinAsync(UserAccount user, string? pin, CancellationToken cancellationToken = default);
}
