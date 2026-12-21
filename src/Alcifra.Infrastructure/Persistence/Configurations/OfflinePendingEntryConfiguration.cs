using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// One journal entry of a staged pending batch (ADR 1230 slice 6): its canonical line and unresolved flag.
public class OfflinePendingEntryConfiguration : IEntityTypeConfiguration<OfflinePendingEntry>
{
    public void Configure(EntityTypeBuilder<OfflinePendingEntry> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.EntryHash).IsRequired().HasMaxLength(64).IsFixedLength();
        builder.Property(e => e.EntryJson).IsRequired();

        builder.HasIndex(e => new { e.PendingBatchRowId, e.Sequence }).IsUnique();
        builder.HasIndex(e => new { e.PendingBatchRowId, e.IdempotencyKey }).IsUnique();
        builder.HasIndex(e => new { e.TenantId, e.TargetDocumentId });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<OfflinePendingBatch>()
            .WithMany()
            .HasForeignKey(e => e.PendingBatchRowId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
