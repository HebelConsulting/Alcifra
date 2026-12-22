using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Domain.SourceExporters;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

public class SourceExporterConfiguration : IEntityTypeConfiguration<SourceExporter>
{
    public void Configure(EntityTypeBuilder<SourceExporter> builder)
    {
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Name).IsRequired().HasMaxLength(200);
        builder.Property(e => e.SourceSystem).IsRequired().HasMaxLength(100);
        builder.Property(e => e.CertificatePem).IsRequired();
        builder.Property(e => e.CertificateThumbprint).IsRequired().HasMaxLength(64);
        builder.Property(e => e.CertificateSerial).IsRequired().HasMaxLength(128);
        builder.Property(e => e.RevocationReason).HasMaxLength(500);

        builder.ToTable(t =>
        {
            t.HasCheckConstraint(
                "CK_SourceExporters_ExactlyOneCreator",
                "(CASE WHEN \"CreatedByUserId\" IS NOT NULL THEN 1 ELSE 0 END + " +
                "CASE WHEN \"CreatedByServiceAccountId\" IS NOT NULL THEN 1 ELSE 0 END) = 1");
            t.HasCheckConstraint(
                "CK_SourceExporters_RevocationShape",
                "(\"RevokedAt\" IS NULL AND \"RevokedByUserId\" IS NULL AND \"RevokedByServiceAccountId\" IS NULL AND \"RevocationReason\" IS NULL) OR " +
                "(\"RevokedAt\" IS NOT NULL AND " +
                "(CASE WHEN \"RevokedByUserId\" IS NOT NULL THEN 1 ELSE 0 END + " +
                "CASE WHEN \"RevokedByServiceAccountId\" IS NOT NULL THEN 1 ELSE 0 END) = 1)");
        });

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<ServiceAccount>()
            .WithMany()
            .HasForeignKey(e => e.ServiceAccountId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<ServiceAccount>()
            .WithMany()
            .HasForeignKey(e => e.CreatedByServiceAccountId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(e => e.RevokedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<ServiceAccount>()
            .WithMany()
            .HasForeignKey(e => e.RevokedByServiceAccountId)
            .OnDelete(DeleteBehavior.Restrict);

        // One registration per certificate and tenant: a revoked row stays as history and the same thumbprint
        // cannot be registered again; rotation registers a new certificate and revokes the old row.
        builder.HasIndex(e => new { e.TenantId, e.CertificateThumbprint }).IsUnique();
        builder.HasIndex(e => new { e.TenantId, e.ServiceAccountId });
        builder.HasIndex(e => new { e.TenantId, e.SourceSystem });
    }
}
