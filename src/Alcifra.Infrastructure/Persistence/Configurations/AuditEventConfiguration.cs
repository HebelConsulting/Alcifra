using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Audit;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// See ADRs "Audit trail (first slice)" and "Audit trail hash chain". Append-only; the (TenantId, Timestamp,
// Id) index backs the newest-first paginated list. Tenant FK Restrict, like every other entity.
public class AuditEventConfiguration : IEntityTypeConfiguration<AuditEvent>
{
    /// <summary>The unique index that guards one fork-free <c>(TenantId, Sequence)</c> chain per tenant (ADR 0318, 1190).</summary>
    public const string SequenceIndexName = "IX_AuditEvents_TenantId_Sequence";

    public void Configure(EntityTypeBuilder<AuditEvent> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.ActorName).IsRequired().HasMaxLength(400);
        builder.Property(e => e.Action).IsRequired().HasMaxLength(100);
        builder.Property(e => e.TargetType).HasMaxLength(100);
        builder.Property(e => e.TargetName).HasMaxLength(400);
        builder.Property(e => e.Details).HasMaxLength(2000);
        builder.Property(e => e.Hash).IsRequired().HasMaxLength(64);
        builder.Property(e => e.Origin).HasMaxLength(32);
        builder.Property(e => e.SyncDeviceName).HasMaxLength(500);
        builder.Property(e => e.SyncCertificateThumbprint).HasMaxLength(64).IsFixedLength();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(e => new { e.TenantId, e.Timestamp, e.Id });
        builder.HasIndex(e => new { e.TenantId, e.SyncBatchId });

        // Unique per-tenant chain position — one fork-free chain per tenant, and the last-resort backstop behind
        // AuditRecorder's per-tenant advisory lock (ADR 0318, 1190).
        builder.HasIndex(e => new { e.TenantId, e.Sequence }).IsUnique().HasDatabaseName(SequenceIndexName);
    }
}
