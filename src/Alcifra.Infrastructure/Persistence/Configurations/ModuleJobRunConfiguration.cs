using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Modules;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

/// <summary>
/// The module-job last-run table (ABI 2.4, ADR 1117): ONE row per (tenant, module, job), overwritten by the
/// next run — the latest state the module reports as its own fact, not a history.
/// </summary>
public class ModuleJobRunConfiguration : IEntityTypeConfiguration<ModuleJobRun>
{
    public void Configure(EntityTypeBuilder<ModuleJobRun> builder)
    {
        builder.HasKey(r => r.Id);

        builder.Property(r => r.ModuleId).IsRequired().HasMaxLength(128);
        builder.Property(r => r.JobKey).IsRequired().HasMaxLength(128);

        // What went wrong, for the module's own status answer: the exception's type and message (or the
        // timeout), truncated. Never a secret or a payload — the job's code composes nothing into it.
        builder.Property(r => r.Failure).HasMaxLength(1000);

        // One row per job: the next run replaces it (last-writer-wins between instances, by the entity's
        // stated exemption), so this table's size is bounded by the loaded modules' declared jobs.
        builder.HasIndex(r => new { r.TenantId, r.ModuleId, r.JobKey }).IsUnique();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(r => r.TenantId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
