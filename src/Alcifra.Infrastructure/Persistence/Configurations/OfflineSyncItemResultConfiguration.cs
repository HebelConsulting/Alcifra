using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// The durable idempotency ledger of applied offline items (ADR 1230 slice 3): one row per applied idempotency key.
public class OfflineSyncItemResultConfiguration : IEntityTypeConfiguration<OfflineSyncItemResult>
{
    public void Configure(EntityTypeBuilder<OfflineSyncItemResult> builder)
    {
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Etag).HasMaxLength(64);

        builder.HasIndex(r => new { r.TenantId, r.UserId, r.IdempotencyKey }).IsUnique();
        builder.HasIndex(r => new { r.TenantId, r.UserId });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(r => r.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(r => r.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
