using System.Collections.Concurrent;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.ApiTests;

public sealed class TestMailBox : IEmailService
{
    private readonly ConcurrentDictionary<string, string> codes = new(StringComparer.OrdinalIgnoreCase);
    public string ReadOtp(string address) => codes[address];
    public Task<bool> SendEmailAsync(string toEmail, string subject, string htmlBody, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> SendEmailAsync(EmailMessage message, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> SendOtpEmailAsync(string toEmail, string otpCode, string purpose = "xác thực tài khoản", int expiryMinutes = 5, CancellationToken cancellationToken = default)
    { codes[toEmail] = otpCode; return Task.FromResult(true); }
    public Task<bool> SendNotificationEmailAsync(string toEmail, string title, string message, string? actionUrl = null, string? actionText = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
}
