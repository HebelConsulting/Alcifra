using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.SourceExporters;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// The durable idempotency ledger of applied offline items (ADR 1230 slice 3): one row per applied idempotency key,
// either from a user's device or from a registered source exporter's migration batch (ADR 1231 slice 3).
public class OfflineSyncItemResultConfiguration : IEntityTypeConfiguration<OfflineSyncItemResult>
{
    public void Configure(EntityTypeBuilder<OfflineSyncItemResult> builder)
    {
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Etag).HasMaxLength(64);
        builder.Property(r => r.SignerKind).HasDefaultValue(OfflineSyncSignerKind.User);

        builder.HasIndex(r => new { r.TenantId, r.UserId, r.IdempotencyKey })
            .IsUnique()
            .HasFilter("\"UserId\" IS NOT NULL");
        builder.HasIndex(r => new { r.TenantId, r.SourceExporterId, r.IdempotencyKey })
            .IsUnique()
            .HasFilter("\"SourceExporterId\" IS NOT NULL");
        builder.HasIndex(r => new { r.TenantId, r.UserId });
        builder.HasIndex(r => new { r.TenantId, r.SourceExporterId });

        builder.ToTable(t => t.HasCheckConstraint(
            "CK_OfflineSyncItemResults_SignerShape",
            "(\"SignerKind\" = 0 AND \"UserId\" IS NOT NULL AND \"SourceExporterId\" IS NULL) OR " +
            "(\"SignerKind\" = 1 AND \"UserId\" IS NULL AND \"SourceExporterId\" IS NOT NULL)"));

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(r => r.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(r => r.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<SourceExporter>()
            .WithMany()
            .HasForeignKey(r => r.SourceExporterId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
