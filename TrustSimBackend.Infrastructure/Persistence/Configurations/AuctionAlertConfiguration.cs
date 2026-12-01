using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.System;

namespace TrustSimBackend.Infrastructure.Persistence.Configurations;

public class AuctionAlertPreferenceConfiguration : IEntityTypeConfiguration<AuctionAlertPreference>
{
    public void Configure(EntityTypeBuilder<AuctionAlertPreference> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.Name).HasMaxLength(100);
        b.Property(x => x.Version).IsConcurrencyToken();
        b.Property(x => x.MinPrice).HasPrecision(18, 2);
        b.Property(x => x.MaxPrice).HasPrecision(18, 2);
        b.HasIndex(x => new { x.UserId, x.IsEnabled });
        b.HasIndex(x => new { x.IsEnabled, x.CarrierId });
        b.HasIndex(x => new { x.IsEnabled, x.CategoryId });
        b.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<SimCarrier>().WithMany().HasForeignKey(x => x.CarrierId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SimCategory>().WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class AuctionAlertEventConfiguration : IEntityTypeConfiguration<AuctionAlertEvent>
{
    public void Configure(EntityTypeBuilder<AuctionAlertEvent> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.Status).HasMaxLength(32);
        b.Property(x => x.LastError).HasMaxLength(1000);
        b.HasIndex(x => x.AuctionId).IsUnique();
        b.HasIndex(x => new { x.Status, x.DueAtUtc });
        b.HasOne<Domain.Entities.Auctions.Auction>().WithMany().HasForeignKey(x => x.AuctionId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class AuctionAlertDeliveryConfiguration : IEntityTypeConfiguration<AuctionAlertDelivery>
{
    public void Configure(EntityTypeBuilder<AuctionAlertDelivery> b)
    {
        b.HasKey(x => x.Id);
        b.Property(x => x.Kind).HasMaxLength(32);
        b.Property(x => x.Status).HasMaxLength(32);
        b.Property(x => x.LastError).HasMaxLength(1000);
        b.HasIndex(x => new { x.AuctionId, x.UserId, x.Kind }).IsUnique();
        b.HasIndex(x => new { x.UserId, x.CreatedAt });
        b.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
        b.HasOne<Domain.Entities.Auctions.Auction>().WithMany().HasForeignKey(x => x.AuctionId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Notification>().WithMany().HasForeignKey(x => x.NotificationId).OnDelete(DeleteBehavior.SetNull);
    }
}
