using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// Offline write-back batches (ADR 1230 slice 3): the signed batch session. Additive; one immutable batch per
// (TenantId, BatchId).
public class OfflineSyncBatchConfiguration : IEntityTypeConfiguration<OfflineSyncBatch>
{
    public void Configure(EntityTypeBuilder<OfflineSyncBatch> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.DeviceName).HasMaxLength(500);
        builder.Property(b => b.CertificateThumbprint).IsRequired().HasMaxLength(64).IsFixedLength();
        builder.Property(b => b.Signature).IsRequired();
        builder.Property(b => b.Nonce).IsRequired().HasMaxLength(64);
        builder.Property(b => b.EntriesHash).IsRequired().HasMaxLength(64).IsFixedLength();

        builder.HasIndex(b => new { b.TenantId, b.BatchId }).IsUnique();
        builder.HasIndex(b => new { b.TenantId, b.UserId });
        builder.HasIndex(b => new { b.TenantId, b.ExpiresAt });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(b => b.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(b => b.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
