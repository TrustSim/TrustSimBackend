using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Entities.Identity;

namespace TrustSimBackend.Infrastructure.Persistence.Configurations.Dispute;

public class DisputeEventConfiguration : IEntityTypeConfiguration<DisputeEvent>
{
    public void Configure(EntityTypeBuilder<DisputeEvent> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.Action).HasMaxLength(40);
        b.Property(x => x.ActorDisplayName).HasMaxLength(200);
        b.Property(x => x.Reason).HasMaxLength(2000);
        b.Property(x => x.FromStatus).HasMaxLength(40);
        b.Property(x => x.ToStatus).HasMaxLength(40);
        b.HasOne<DisputeTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.TicketId, x.OccurredAtUtc, x.Id });
        b.HasIndex(x => new { x.TicketId, x.ActorUserId, x.Action, x.RequestId }).IsUnique().HasFilter("request_id IS NOT NULL");
    }
}
public class DisputeAssetConfiguration : IEntityTypeConfiguration<DisputeAsset>
{
    public void Configure(EntityTypeBuilder<DisputeAsset> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.ContentType).HasMaxLength(30);
        b.Property(x => x.FileName).HasMaxLength(200);
        b.Property(x => x.Description).HasMaxLength(500);
        b.HasOne<DisputeTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TradeTransaction>().WithMany().HasForeignKey(x => x.TradeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UploadedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.TicketId, x.UploadedAtUtc });
        b.HasIndex(x => new { x.UploadedByUserId, x.UploadedAtUtc });
        b.HasIndex(x => new { x.TicketId, x.ExpiresAtUtc });
    }
}
public class TradeDisputeHoldConfiguration : IEntityTypeConfiguration<TradeDisputeHold>
{
    public void Configure(EntityTypeBuilder<TradeDisputeHold> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.Version).IsConcurrencyToken();
        b.Property(x => x.ReleaseReason).HasMaxLength(500);
        b.HasOne<TradeTransaction>().WithMany().HasForeignKey(x => x.TradeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DisputeTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.TradeId).IsUnique().HasFilter("released_at_utc IS NULL");
        b.HasIndex(x => x.TicketId);
    }
}
public class DisputeOutboxConfiguration : IEntityTypeConfiguration<DisputeOutboxMessage>
{
    public void Configure(EntityTypeBuilder<DisputeOutboxMessage> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.Action).HasMaxLength(40);
        b.Property(x => x.LastError).HasMaxLength(1000);
        b.HasIndex(x => new { x.ProcessedAtUtc, x.ManualRecoveryRequired, x.AvailableAtUtc });
        b.HasOne<DisputeTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Restrict);
    }
}
