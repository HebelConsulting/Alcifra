using Microsoft.EntityFrameworkCore;

namespace Alcifra.Infrastructure.Persistence;

// Certificate registry and attestation tables (#1790, ADRs 0935/0963), kept in their own partial so the central
// context stays under the 1000-line ceiling.
public partial class AlcifraDbContext
{
    // The core's certificate registry (#1790, ADR 0935): derived from Certificate documents, machine-owned.
    public DbSet<Alcifra.Domain.Certificates.EnrolledCertificate> EnrolledCertificates => Set<Alcifra.Domain.Certificates.EnrolledCertificate>();

    // Attested enrolment (#1790, ADR 0963): the installation's trusted roots, a tenant's switched-off ones, the evidence.
    public DbSet<Alcifra.Domain.Certificates.TrustedAttestationRoot> TrustedAttestationRoots => Set<Alcifra.Domain.Certificates.TrustedAttestationRoot>();
    public DbSet<Alcifra.Domain.Certificates.TenantDisabledAttestationRoot> TenantDisabledAttestationRoots => Set<Alcifra.Domain.Certificates.TenantDisabledAttestationRoot>();
    public DbSet<Alcifra.Domain.Certificates.CertificateAttestation> CertificateAttestations => Set<Alcifra.Domain.Certificates.CertificateAttestation>();
}
