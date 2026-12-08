using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Diagnostics;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// Client installs as last reported at logon (#2684, ADR 1146). One row per user+instance — the unique index is the
// upsert's identity — and LastSeenAt backs the 90-day prune.
public class ClientInstanceConfiguration : IEntityTypeConfiguration<ClientInstance>
{
    public void Configure(EntityTypeBuilder<ClientInstance> builder)
    {
        builder.HasKey(i => i.Id);
        builder.Property(i => i.ClientKind).IsRequired().HasMaxLength(16);
        builder.Property(i => i.ClientVersion).IsRequired().HasMaxLength(40);
        builder.Property(i => i.OperatingSystem).HasMaxLength(100);

        builder.HasIndex(i => new { i.TenantId, i.UserId, i.InstanceId }).IsUnique();
        builder.HasIndex(i => i.LastSeenAt);

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(i => i.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(i => i.UserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
