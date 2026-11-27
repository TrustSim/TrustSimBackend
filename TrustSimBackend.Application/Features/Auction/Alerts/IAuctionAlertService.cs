using System.ComponentModel.DataAnnotations;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.Auction.Alerts;

public class AuctionAlertInput
{
    [Required, StringLength(100, MinimumLength = 1)] public string Name { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public AuctionType? AuctionType { get; set; }
    public Guid? CarrierId { get; set; }
    public Guid? CategoryId { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public long ExpectedVersion { get; set; }
}

public class AuctionAlertSettings
{
    public bool Enabled { get; set; }
    public int MaxPreferences { get; set; } = 10;
    public int DailyLimit { get; set; } = 2;
    public int MinGapHours { get; set; } = 6;
    public int MinRemainingMinutes { get; set; } = 15;
    public bool AllowShortRegistrationWindow { get; set; } = true;
    public int BatchSize { get; set; } = 100;
    public int BatchesPerTick { get; set; } = 10;
}

public interface IAuctionAlertService
{
    Task<IReadOnlyList<AuctionAlertPreference>> ListAsync(Guid userId, CancellationToken ct);
    Task<AuctionAlertPreference> SaveAsync(Guid userId, Guid? id, AuctionAlertInput input, CancellationToken ct);
    Task DeleteAsync(Guid userId, Guid id, long expectedVersion, CancellationToken ct);
    Task<AuctionAlertOperations> OperationsAsync(CancellationToken ct);
    Task RetryAsync(Guid id, bool delivery, CancellationToken ct);
}

public record AuctionAlertOperations(int PendingEvents, int PendingRealtime, DateTime? OldestDueAt,
    IReadOnlyList<AuctionAlertEvent> FailedEvents, IReadOnlyList<AuctionAlertDelivery> FailedDeliveries);
