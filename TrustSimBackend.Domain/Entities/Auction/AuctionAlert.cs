using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Domain.Entities.Auctions;

public class AuctionAlertPreference
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string Name { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public AuctionType? AuctionType { get; set; }
    public Guid? CarrierId { get; set; }
    public Guid? CategoryId { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public long Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastSentAt { get; set; }
}

// Durable work is committed with the auction. A cursor bounds each matching transaction.
public class AuctionAlertEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AuctionId { get; set; }
    public DateTime DueAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? Cursor { get; set; }
    public string Status { get; set; } = "PENDING";
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

public class AuctionAlertDelivery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AuctionId { get; set; }
    public Guid UserId { get; set; }
    public string Kind { get; set; } = "AUCTION_MATCHED";
    public Guid? MatchedPreferenceId { get; set; }
    public Guid? NotificationId { get; set; }
    public string Status { get; set; } = "PENDING";
    public DateTime CreatedAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime NextAttemptAtUtc { get; set; }
    public Guid? LeaseToken { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}
