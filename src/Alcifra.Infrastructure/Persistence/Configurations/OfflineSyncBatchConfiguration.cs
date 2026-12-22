using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.SourceExporters;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// Offline write-back and migration batches (ADR 1230 slice 3; ADR 1231 slice 3): the signed batch session, one
// immutable batch per (TenantId, BatchId), with either a user or a registered source exporter as signer.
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
        builder.Property(b => b.MigrationTargetName).HasMaxLength(500);
        builder.Property(b => b.SignerKind).HasDefaultValue(OfflineSyncSignerKind.User);

        builder.HasIndex(b => new { b.TenantId, b.BatchId }).IsUnique();
        builder.HasIndex(b => new { b.TenantId, b.UserId });
        builder.HasIndex(b => new { b.TenantId, b.SourceExporterId });
        builder.HasIndex(b => new { b.TenantId, b.SourceExporterTargetId });
        builder.HasIndex(b => new { b.TenantId, b.ExpiresAt });

        builder.ToTable(t =>
        {
            t.HasCheckConstraint(
                "CK_OfflineSyncBatches_SignerShape",
                "(\"SignerKind\" = 0 AND \"UserId\" IS NOT NULL AND \"SourceExporterId\" IS NULL AND \"DeviceId\" IS NOT NULL " +
                "AND \"MigrationTargetKind\" IS NULL AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NULL " +
                "AND \"SourceArchiveId\" IS NULL AND \"SourceExporterTargetId\" IS NULL) OR " +
                "(\"SignerKind\" = 1 AND \"UserId\" IS NULL AND \"SourceExporterId\" IS NOT NULL AND \"DeviceId\" IS NULL " +
                "AND \"SourceArchiveId\" IS NOT NULL AND " +
                "((\"SourceExporterTargetId\" IS NULL AND \"MigrationTargetKind\" IS NOT NULL AND " +
                "((\"MigrationTargetKind\" = 0 AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NOT NULL) OR " +
                "(\"MigrationTargetKind\" = 1 AND \"MigrationTargetFolderId\" IS NOT NULL AND \"MigrationTargetName\" IS NULL))) OR " +
                "(\"SourceExporterTargetId\" IS NOT NULL AND \"MigrationTargetKind\" IS NULL AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NULL)))");
        });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(b => b.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(b => b.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<SourceExporter>()
            .WithMany()
            .HasForeignKey(b => b.SourceExporterId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<SourceExporterTarget>()
            .WithMany()
            .HasForeignKey(b => b.SourceExporterTargetId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
