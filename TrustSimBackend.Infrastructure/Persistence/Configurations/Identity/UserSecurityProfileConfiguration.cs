using Microsoft.EntityFrameworkCore;
using TrustSimBackend.Domain.Entities.Identity;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TrustSimBackend.Infrastructure.Persistence.Configurations.Identity
{
    public class UserSecurityProfileConfiguration : IEntityTypeConfiguration<UserSecurityProfile>
    {
        public void Configure(EntityTypeBuilder<UserSecurityProfile> builder)
        {

            builder.HasKey(u => u.Id);

            builder.HasOne(s => s.UserAccount).WithMany(a => a.UserSecurityProfiles)
                .HasForeignKey(s => s.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(u => u.UserAccountId)
                .IsUnique()
                .HasFilter("is_active = true AND user_security_profile_status = 'ACTIVE'");

            builder.HasIndex(u => new { u.UserAccountId, u.UserSecurityProfileStatus });

            builder.Property(u => u.SignatureName).IsRequired().HasMaxLength(100);
            builder.Property(u => u.IsActive).IsRequired().HasDefaultValue(false);
            builder.Property(u => u.HsmKeyLabel).HasMaxLength(200);
            builder.Property(u => u.KeyAlgorithm).IsRequired().HasMaxLength(64);
            builder.Property(u => u.RequireHandwrittenMatch).IsRequired().HasDefaultValue(false);
            builder.Property(u => u.BaselineSignatureImageBase64);
            builder.Property(u => u.BaselineSignatureStrokesJson);

            builder.Property(u => u.KeyHash).HasMaxLength(128);
            builder.Property(u => u.PublicKey).IsRequired().HasMaxLength(2000);
            builder.Property(u => u.EncryptedPrivateKey).HasMaxLength(4000);

            builder.Property(u => u.KeyGeneratedAt).IsRequired();

            builder.Property(u => u.UserSecurityProfileStatus).IsRequired().HasConversion<string>().HasMaxLength(50);

            
            

            
            
            
        }
    }
}