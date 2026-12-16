using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Triển khai xác thực mã PIN 6 số bằng PBKDF2-SHA256 kèm salt ngẫu nhiên và chống dò mã brute-force.
/// </summary>
public sealed class UserPinService : IUserPinService
{
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private static readonly Regex SixDigitPinRegex = new(@"^\d{6}$", RegexOptions.Compiled);

    private readonly IUnitOfWork _unitOfWork;
    private readonly SecurityPolicySettings _securityPolicies;

    public UserPinService(
        IUnitOfWork unitOfWork,
        IOptions<SecurityPolicySettings> securityPolicyOptions)
    {
        _unitOfWork = unitOfWork;
        _securityPolicies = securityPolicyOptions.Value;
    }

    public bool IsValidPinFormat(string? pin)
        => !string.IsNullOrWhiteSpace(pin) && SixDigitPinRegex.IsMatch(pin.Trim());

    public string HashPin(string pin)
    {
        if (!IsValidPinFormat(pin))
        {
            throw new BadRequestException("Mã PIN phải gồm đúng 6 chữ số.");
        }

        var iterations = _securityPolicies.UserPinHashingIterations;
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin.Trim(), salt, iterations, HashAlgorithmName.SHA256, KeySize);
        return $"{iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    public bool VerifyPinHash(string pin, string storedHash)
    {
        if (!IsValidPinFormat(pin) || string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        var parts = storedHash.Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var iterations))
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            var expectedHash = Convert.FromBase64String(parts[2]);
            var actualHash = Rfc2898DeriveBytes.Pbkdf2(pin.Trim(), salt, iterations, HashAlgorithmName.SHA256, expectedHash.Length);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch
        {
            return false;
        }
    }

    public async Task VerifyAndEnforcePinAsync(UserAccount user, string? pin, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(user.TransactionPinHash))
        {
            throw new BadRequestException("Tài khoản chưa thiết lập mã PIN 6 số. Vui lòng thiết lập mã PIN trước. [PIN_NOT_CONFIGURED]");
        }

        var now = DateTime.UtcNow;
        if (user.PinLockedUntil.HasValue && user.PinLockedUntil.Value > now)
        {
            var remainingMinutes = Math.Ceiling((user.PinLockedUntil.Value - now).TotalMinutes);
            throw new BadRequestException($"Mã PIN đang bị tạm khóa do nhập sai nhiều lần. Vui lòng thử lại sau {remainingMinutes} phút.");
        }

        if (!IsValidPinFormat(pin))
        {
            throw new BadRequestException("Vui lòng nhập đúng mã PIN gồm 6 chữ số.");
        }

        if (!VerifyPinHash(pin!, user.TransactionPinHash))
        {
            var maxFailedAttempts = _securityPolicies.UserPinMaxFailedAttempts;
            var lockMinutes = _securityPolicies.UserPinLockMinutes;

            user.PinFailedAttempts += 1;
            if (user.PinFailedAttempts >= maxFailedAttempts)
            {
                user.PinLockedUntil = now.AddMinutes(lockMinutes);
            }

            _unitOfWork.Users.Update(user);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            if (user.PinLockedUntil.HasValue && user.PinLockedUntil.Value > now)
            {
                throw new BadRequestException($"Bạn đã nhập sai mã PIN quá {maxFailedAttempts} lần. Tài khoản tạm khóa xác thực PIN trong {lockMinutes} phút.");
            }

            var remaining = maxFailedAttempts - user.PinFailedAttempts;
            throw new BadRequestException($"Mã PIN không chính xác. Bạn còn {remaining} lần thử trước khi bị tạm khóa.");
        }

        if (user.PinFailedAttempts > 0 || user.PinLockedUntil.HasValue)
        {
            user.PinFailedAttempts = 0;
            user.PinLockedUntil = null;
            _unitOfWork.Users.Update(user);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }
}
