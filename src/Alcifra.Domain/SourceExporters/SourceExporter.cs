using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.SourceExporters;

// A trusted source-exporter identity (ADR 1231, slice 1): a dedicated ServiceAccount with an administrator-registered
// signing certificate. It is deliberately NOT a reader certificate: its key signs archive covers and batch-sync
// batches (X.509 KeyUsage DigitalSignature only), never receives an envelope, and is verified by its thumbprint.
public class SourceExporter : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid ServiceAccountId { get; set; }

    /// <summary>A human-readable label for the administrator's listing.</summary>
    public required string Name { get; set; }

    /// <summary>The source system this exporter reads, e.g. "archive" or "documents" — lower-case token.</summary>
    public required string SourceSystem { get; set; }

    /// <summary>The PUBLIC leaf certificate (PEM), never a private key.</summary>
    public required string CertificatePem { get; set; }

    /// <summary>SHA-256 of the leaf, uppercase hex. Unique per tenant among live registrations.</summary>
    public required string CertificateThumbprint { get; set; }

    /// <summary>The issuer's serial, uppercase hex.</summary>
    public required string CertificateSerial { get; set; }

    public DateTimeOffset NotBefore { get; set; }

    public DateTimeOffset NotAfter { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    // Exactly one creator is set — the administrator acted as a User or as a ServiceAccount (same shape as AclEntry
    // and DocumentVersion's creator pair). Never set by hand; SaveChanges' invariants and the CHECK enforce it.
    public Guid? CreatedByUserId { get; set; }

    public Guid? CreatedByServiceAccountId { get; set; }

    // null = trusted and usable. Once revoked, the certificate is refused at every verification; the row stays as
    // history, so the same thumbprint cannot be silently re-registered without an explicit rotation.
    public DateTimeOffset? RevokedAt { get; set; }

    public Guid? RevokedByUserId { get; set; }

    public Guid? RevokedByServiceAccountId { get; set; }

    public string? RevocationReason { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
