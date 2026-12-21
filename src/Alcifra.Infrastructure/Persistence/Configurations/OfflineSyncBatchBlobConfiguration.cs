using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// One content blob declared by an offline write-back batch and its staging acknowledgment (ADR 1230 slice 3).
public class OfflineSyncBatchBlobConfiguration : IEntityTypeConfiguration<OfflineSyncBatchBlob>
{
    public void Configure(EntityTypeBuilder<OfflineSyncBatchBlob> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Sha256).IsRequired().HasMaxLength(64).IsFixedLength();
        builder.Property(b => b.ContentType).HasMaxLength(255);

        builder.HasIndex(b => new { b.BatchRowId, b.Sha256 }).IsUnique();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(b => b.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<OfflineSyncBatch>()
            .WithMany()
            .HasForeignKey(b => b.BatchRowId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
