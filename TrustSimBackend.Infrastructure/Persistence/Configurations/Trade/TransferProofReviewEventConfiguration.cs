using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TrustSimBackend.Domain.Entities.Trade;

namespace TrustSimBackend.Infrastructure.Persistence.Configurations.Trade;

public class TransferProofReviewEventConfiguration : IEntityTypeConfiguration<TransferProofReviewEvent>
{
    public void Configure(EntityTypeBuilder<TransferProofReviewEvent> builder)
    {
        builder.HasKey(x => x.Id);

        builder.Property(x => x.ActorDisplayNameSnapshot)
               .IsRequired()
               .HasMaxLength(200);

        builder.Property(x => x.Action)
               .IsRequired()
               .HasConversion<string>()
               .HasMaxLength(50);

        builder.Property(x => x.Reason)
               .HasMaxLength(500);

        builder.Property(x => x.FromStatus)
               .HasConversion<string>()
               .HasMaxLength(50);

        builder.Property(x => x.ToStatus)
               .HasConversion<string>()
               .HasMaxLength(50);

        builder.Property(x => x.MetadataJson)
               .HasMaxLength(2000);

        builder.HasOne(x => x.TransferProof)
               .WithMany(p => p.ReviewEvents)
               .HasForeignKey(x => x.TransferProofId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(x => x.ActorUser)
               .WithMany()
               .HasForeignKey(x => x.ActorUserId)
               .OnDelete(DeleteBehavior.Restrict);

        // Timeline sort deterministic: (OccurredAtUtc, Id)
        builder.HasIndex(x => new { x.TransferProofId, x.OccurredAtUtc, x.Id });

        // Chống ghi trùng OPENED khi client retry cùng openRequestId
        builder.HasIndex(x => new { x.TransferProofId, x.ActorUserId, x.OpenRequestId })
               .IsUnique()
               .HasFilter("open_request_id IS NOT NULL");
    }
}
