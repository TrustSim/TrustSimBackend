using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TrustSimBackend.Domain.Entities.Trade;

namespace TrustSimBackend.Infrastructure.Persistence.Configurations.Trade;

public class TransferProofOutboxMessageConfiguration : IEntityTypeConfiguration<TransferProofOutboxMessage>
{
    public void Configure(EntityTypeBuilder<TransferProofOutboxMessage> builder)
    {
        builder.HasKey(x => x.Id);

        builder.Property(x => x.DeduplicationKey)
               .IsRequired()
               .HasMaxLength(200);

        builder.Property(x => x.MessageType)
               .IsRequired()
               .HasMaxLength(80);

        builder.Property(x => x.PayloadJson)
               .IsRequired()
               .HasMaxLength(4000);

        builder.Property(x => x.Status)
               .IsRequired()
               .HasMaxLength(30)
               .HasDefaultValue("PENDING");

        builder.Property(x => x.LastError)
               .HasMaxLength(1000);

        builder.Property(x => x.LockedBy)
               .HasMaxLength(100);

        builder.HasIndex(x => x.DeduplicationKey).IsUnique();
        builder.HasIndex(x => new { x.Status, x.NextAttemptAtUtc, x.CreatedAtUtc });
        builder.HasIndex(x => new { x.Status, x.LockedUntilUtc });
    }
}
