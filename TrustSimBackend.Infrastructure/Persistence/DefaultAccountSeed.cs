using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Persistence;

internal sealed class DefaultAccountSeed
{
    public Guid Id { get; init; }
    public Guid ProfileId { get; init; }
    public Guid WalletId { get; init; }
    public Guid SecurityId { get; init; }
    public string UserName { get; init; } = "";
    public string Email { get; init; } = "";
    public UserRole Role { get; init; }
    public string FullName { get; init; } = "";
    public string Phone { get; init; } = "";
    public string Identity { get; init; } = "";
    public DateTime Dob { get; init; }
    public VerificationStatus Status { get; init; }
    public decimal Available { get; init; }
    public decimal Locked { get; init; }
    public bool HasPki { get; init; }
}
