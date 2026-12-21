using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Certificates;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// The core's certificate registry (#1790, ADR 0935): one row per Certificate document, derived from it. Keyed by
// the document, cascading with it (a purged certificate document takes its row) and with its holder. The
// (TenantId, UserId) index answers "this reader's certificates"; (TenantId, Thumbprint) is unique, so a key is
// enrolled once per tenant (the Encryption Module's own rule, carried over).
public class EnrolledCertificateConfiguration : IEntityTypeConfiguration<EnrolledCertificate>
{
    public void Configure(EntityTypeBuilder<EnrolledCertificate> builder)
    {
        builder.HasKey(c => c.DocumentId);
        builder.Property(c => c.DocumentId).ValueGeneratedNever();
        builder.Property(c => c.CertificatePem).IsRequired();
        builder.Property(c => c.Label).IsRequired().HasMaxLength(500);
        builder.Property(c => c.Thumbprint).IsRequired().HasMaxLength(64);
        builder.Property(c => c.Serial).IsRequired().HasMaxLength(200);
        builder.Property(c => c.RevocationReason).HasMaxLength(500);   // #2278
        builder.Property(c => c.AttestationRootThumbprint).HasMaxLength(64).IsFixedLength();   // ADR 0963
        builder.Property(c => c.Purpose).HasDefaultValue(CertificatePurpose.Reader);   // ADR 1230
        builder.Property(c => c.DeviceName).HasMaxLength(500);

        builder.HasIndex(c => new { c.TenantId, c.UserId });
        // One UNREVOKED enrolment per certificate and tenant (#2317): a revoked one stays in history, and the same certificate
        // may be enrolled again beside it (owner, 2026-11-11).
        builder.HasIndex(c => new { c.TenantId, c.Thumbprint }).IsUnique().HasFilter("\"RevokedAt\" IS NULL");
        // One active OFFLINE-SIGNING certificate per user and device (ADR 1230): a reader row is outside the filter.
        builder.HasIndex(c => new { c.TenantId, c.UserId, c.DeviceId }).IsUnique()
            .HasFilter("\"RevokedAt\" IS NULL AND \"Purpose\" = 1");

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(c => c.TenantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Document>()
            .WithMany()
            .HasForeignKey(c => c.DocumentId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(c => c.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
