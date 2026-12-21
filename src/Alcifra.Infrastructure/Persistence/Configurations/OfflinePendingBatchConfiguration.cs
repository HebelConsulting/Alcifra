using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// Staged pending-sync batches (ADR 1230 slice 6): a user-scoped transport store for another device's unresolved
// items. Additive; one immutable manifest per (TenantId, BatchId), swept after expiry.
public class OfflinePendingBatchConfiguration : IEntityTypeConfiguration<OfflinePendingBatch>
{
    public void Configure(EntityTypeBuilder<OfflinePendingBatch> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.DeviceName).HasMaxLength(500);
        builder.Property(b => b.EntriesHash).IsRequired().HasMaxLength(64).IsFixedLength();

        builder.HasIndex(b => new { b.TenantId, b.BatchId }).IsUnique();
        builder.HasIndex(b => new { b.TenantId, b.UserId, b.ExpiresAt });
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
