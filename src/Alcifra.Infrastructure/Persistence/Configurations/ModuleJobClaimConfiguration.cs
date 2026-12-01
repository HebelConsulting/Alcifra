using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Modules;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

/// <summary>
/// The module-job claim table (ABI 2.4, ADR 1117). The UNIQUE key over (tenant, module, job, item) is the
/// claim's second half: the expired-lease <c>ExecuteUpdate</c> is the compare-and-swap, and this index makes
/// the racing INSERT lose loudly instead of creating a second claim.
/// </summary>
public class ModuleJobClaimConfiguration : IEntityTypeConfiguration<ModuleJobClaim>
{
    public void Configure(EntityTypeBuilder<ModuleJobClaim> builder)
    {
        builder.HasKey(c => c.Id);

        builder.Property(c => c.ModuleId).IsRequired().HasMaxLength(128);
        builder.Property(c => c.JobKey).IsRequired().HasMaxLength(128);

        // The module's own key for an item: an id, a composed key — opaque to the core, bounded so a
        // runaway composer cannot make the index unbounded.
        builder.Property(c => c.ItemKey).IsRequired().HasMaxLength(200);

        builder.HasIndex(c => new { c.TenantId, c.ModuleId, c.JobKey, c.ItemKey }).IsUnique();

        // The worker's periodic purge of claim rows whose lease lapsed long ago (a module row deleted
        // without the job ever seeing it again): without this index the purge scans the whole table.
        builder.HasIndex(c => c.ClaimedUntil);

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(c => c.TenantId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
