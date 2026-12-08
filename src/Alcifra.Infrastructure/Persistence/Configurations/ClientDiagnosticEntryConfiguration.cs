using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Diagnostics;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// Client diagnostics (#2684, ADR 1146). Append-only, tenant-scoped uploads; the two indexes back the administrator's
// listing (per user, newest first) and the level/time filter, and the retention sweep's age delete rides ReceivedAt.
public class ClientDiagnosticEntryConfiguration : IEntityTypeConfiguration<ClientDiagnosticEntry>
{
    public void Configure(EntityTypeBuilder<ClientDiagnosticEntry> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Category).IsRequired().HasMaxLength(200);
        builder.Property(e => e.Message).IsRequired().HasMaxLength(4000);
        builder.Property(e => e.Exception).HasMaxLength(2000);
        builder.Property(e => e.ClientKind).IsRequired().HasMaxLength(16);
        builder.Property(e => e.ClientVersion).IsRequired().HasMaxLength(40);
        builder.Property(e => e.DeviceLabel).HasMaxLength(100);
        builder.Property(e => e.CorrelationId).HasMaxLength(100);

        builder.HasIndex(e => new { e.TenantId, e.UserId, e.ReceivedAt });
        builder.HasIndex(e => new { e.TenantId, e.Level, e.ReceivedAt });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
