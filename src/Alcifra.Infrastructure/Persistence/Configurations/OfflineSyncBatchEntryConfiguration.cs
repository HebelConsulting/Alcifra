using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// One selected journal entry of an offline write-back batch (ADR 1230 slice 3): its signed line, result and mapping.
public class OfflineSyncBatchEntryConfiguration : IEntityTypeConfiguration<OfflineSyncBatchEntry>
{
    public void Configure(EntityTypeBuilder<OfflineSyncBatchEntry> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.EntryHash).IsRequired().HasMaxLength(64).IsFixedLength();
        builder.Property(e => e.EntryJson).IsRequired();
        builder.Property(e => e.ResultCode).HasMaxLength(64);
        builder.Property(e => e.ResultEtag).HasMaxLength(64);

        builder.HasIndex(e => new { e.BatchRowId, e.Sequence }).IsUnique();
        builder.HasIndex(e => new { e.BatchRowId, e.IdempotencyKey }).IsUnique();
        builder.HasIndex(e => new { e.TenantId, e.TargetDocumentId });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<OfflineSyncBatch>()
            .WithMany()
            .HasForeignKey(e => e.BatchRowId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
