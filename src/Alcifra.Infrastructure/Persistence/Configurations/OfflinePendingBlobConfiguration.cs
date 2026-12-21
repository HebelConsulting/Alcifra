using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// One content blob declared by a staged pending batch and its upload acknowledgment (ADR 1230 slice 6).
public class OfflinePendingBlobConfiguration : IEntityTypeConfiguration<OfflinePendingBlob>
{
    public void Configure(EntityTypeBuilder<OfflinePendingBlob> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Sha256).IsRequired().HasMaxLength(64).IsFixedLength();
        builder.Property(b => b.ContentType).HasMaxLength(255);

        builder.HasIndex(b => new { b.PendingBatchRowId, b.Sha256 }).IsUnique();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(b => b.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<OfflinePendingBatch>()
            .WithMany()
            .HasForeignKey(b => b.PendingBatchRowId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
