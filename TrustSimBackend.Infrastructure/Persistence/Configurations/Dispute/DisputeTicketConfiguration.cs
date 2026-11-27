using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TrustSimBackend.Domain.Entities.Dispute;

namespace TrustSimBackend.Infrastructure.Persistence.Configurations.Dispute;

public class DisputeTicketConfiguration : IEntityTypeConfiguration<DisputeTicket>
{
    public void Configure(EntityTypeBuilder<DisputeTicket> builder)
    {
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Reason).IsRequired().HasMaxLength(1000);
        builder.Property(x => x.Category).HasMaxLength(40).HasDefaultValue("OTHER");
        builder.Property(x => x.Version).IsConcurrencyToken().HasDefaultValue(1L);
        builder.Property(x => x.PriorityReason).HasMaxLength(500);
        builder.Property(x => x.CreateRequestHash).HasMaxLength(64);
        builder.HasOne(x => x.AssignedToUser).WithMany().HasForeignKey(x => x.AssignedToUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.Status, x.AssignedToUserId, x.ReviewDueAt });
        builder.HasIndex(x => new { x.Status, x.IsPriority, x.CreatedDate, x.Id });
        builder.HasIndex(x => new { x.ComplainantId, x.CreateRequestId }).IsUnique().HasFilter("create_request_id IS NOT NULL");
        builder.HasIndex(x => x.TradeTransactionId).IsUnique().HasDatabaseName("ix_dispute_active_trade")
            .HasFilter("status IN ('OPEN', 'INVESTIGATING')");

        builder.Property(x => x.Status)
               .IsRequired()
               .HasConversion<string>()
               .HasMaxLength(30);

        builder.Property(x => x.AdminResolutionNotes).HasMaxLength(2000);

        builder.HasOne(x => x.TradeTransaction)
               .WithMany(t => t.DisputeTickets)
               .HasForeignKey(x => x.TradeTransactionId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(x => x.Complainant)
               .WithMany()
               .HasForeignKey(x => x.ComplainantId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(x => x.ResolvedByAdmin)
               .WithMany()
               .HasForeignKey(x => x.ResolvedByAdminId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => x.TradeTransactionId);
        builder.HasIndex(x => x.ComplainantId);
        builder.HasIndex(x => x.Status);
    }
}
