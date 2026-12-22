using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Documents;
using Alcifra.Domain.SourceExporters;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

public class SourceExporterTargetConfiguration : IEntityTypeConfiguration<SourceExporterTarget>
{
    public void Configure(EntityTypeBuilder<SourceExporterTarget> builder)
    {
        builder.HasKey(t => t.Id);

        // One registered migration per target root, and one per source archive/root pair: two exporters cannot
        // silently share a target or the same source identity (ADR 1242, slice 4).
        builder.HasIndex(t => new { t.TenantId, t.TargetRootDocumentId }).IsUnique();
        builder.HasIndex(t => new { t.TenantId, t.SourceArchiveId, t.SourceRootDocumentId }).IsUnique();
        builder.HasIndex(t => new { t.TenantId, t.SourceExporterId });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(t => t.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<SourceExporter>()
            .WithMany()
            .HasForeignKey(t => t.SourceExporterId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Document>()
            .WithMany()
            .HasForeignKey(t => t.TargetRootDocumentId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
