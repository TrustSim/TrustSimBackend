using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Financial;

namespace TrustSimBackend.Infrastructure.Persistence.Configurations.Dispute;

public class DisputeFinancialSettlementConfiguration : IEntityTypeConfiguration<DisputeFinancialSettlement>
{
    public void Configure(EntityTypeBuilder<DisputeFinancialSettlement> b)
    {
        b.HasKey(x => x.Id);
        b.HasIndex(x => x.TicketId).IsUnique();
        b.HasIndex(x => x.EscrowId).IsUnique();
        b.HasIndex(x => new { x.ActorUserId, x.RequestId }).IsUnique();
        b.Property(x => x.Action).HasMaxLength(30);
        b.Property(x => x.Reason).HasMaxLength(1000);
        b.Property(x => x.RequestHash).HasMaxLength(64);
        b.Property(x => x.JournalCode).HasMaxLength(100);
        b.Property(x => x.EscrowAmount).HasPrecision(18, 2);
        b.Property(x => x.PlatformFeeAmount).HasPrecision(18, 2);
        b.Property(x => x.RecipientAmount).HasPrecision(18, 2);
        b.HasOne<DisputeTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TradeTransaction>().WithMany().HasForeignKey(x => x.TradeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Escrow>().WithMany().HasForeignKey(x => x.EscrowId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<LedgerJournal>().WithMany().HasForeignKey(x => x.LedgerJournalId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Wallet>().WithMany().HasForeignKey(x => x.RecipientWalletId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.RecipientUserId).OnDelete(DeleteBehavior.Restrict);
    }
}
