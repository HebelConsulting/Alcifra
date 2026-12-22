using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.SourceExporters;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

public class SourceExporterEntityLinkConfiguration : IEntityTypeConfiguration<SourceExporterEntityLink>
{
    public void Configure(EntityTypeBuilder<SourceExporterEntityLink> builder)
    {
        builder.HasKey(l => l.Id);

        // One mapping per source entity per source archive, and the ownership lookup by target entity
        // (ADR 1242, slice 4).
        builder.HasIndex(l => new { l.TenantId, l.SourceExporterId, l.SourceArchiveId, l.Kind, l.SourceEntityId }).IsUnique();
        builder.HasIndex(l => new { l.TenantId, l.SourceExporterId, l.SourceArchiveId, l.Kind, l.TargetEntityId });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(l => l.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<SourceExporter>()
            .WithMany()
            .HasForeignKey(l => l.SourceExporterId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
