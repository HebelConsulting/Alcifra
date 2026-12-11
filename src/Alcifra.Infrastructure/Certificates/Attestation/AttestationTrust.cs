using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Certificates.Policy;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Certificates.Attestation;

/// <summary>
/// Which attested certificates a tenant accepts NOW (#1790, ADR 0963): attested to a root the installation has switched
/// on and the tenant has not switched off; or, where the tenant admits certificates without attestation, any key with
/// no evidence — hardware or software (ADR 1158).
/// A software key is attested by its App Attest verdict instead, and addresses its holder exactly where the tenant allows
/// software keys (#2739, ADR 1154). Asked at every reader answer, so a switch takes effect without touching a certificate.
/// </summary>
public sealed record AttestationTrust(bool UnattestedAllowed, IReadOnlySet<string> TrustedRoots, IReadOnlyDictionary<string, string> RootNames)
{
    /// <summary>
    /// Whether the tenant allows a SOFTWARE reader key — one that can be exported from the device (ADR 1128) — as the
    /// certificate policy states it NOW (#2739, ADR 1154). Only an App Attest row is admitted by it, and only while it is
    /// on; a hardware certificate's addressability never reads it.
    /// </summary>
    public bool SoftwareAllowed { get; init; }

    /// <summary>
    /// The state a certificate is in for this tenant: attested to a trusted root; or, for a software key whose App Attest
    /// proof verified at enrolment (<paramref name="format"/> is <see cref="AppAttestVerifier.Format"/>), attested while
    /// the tenant allows software keys. A root outranks the format: hardware evidence is what it is.
    /// </summary>
    public AttestationState StateOf(string? rootThumbprint, string? format = null) =>
        rootThumbprint is not null
            ? TrustedRoots.Contains(rootThumbprint) ? AttestationState.Attested : AttestationState.RootNotTrusted
            : IsSoftwareAttestation(format) && SoftwareAllowed ? AttestationState.Attested
            : AttestationState.NotAttested;

    /// <summary>
    /// Whether a certificate in this state addresses its holder: attested, or the tenant accepting the rest (ADR 0963).
    /// The unattested switch admits a certificate with NO EVIDENCE — a token that cannot attest, an unknown root, and
    /// the post-quantum software certificate alike. It no longer admits an App Attest software key: that verdict IS
    /// evidence, and a software key answers only to its own rung (#2738 decision 2026-12-11, ADR 1158).
    /// </summary>
    public bool Addresses(string? rootThumbprint, string? format = null) =>
        StateOf(rootThumbprint, format) == AttestationState.Attested
        || (UnattestedAllowed && !IsSoftwareAttestation(format));

    /// <summary>Whether a stored attestation's format is the App Attest verdict a software enrolment records (#2739).</summary>
    public static bool IsSoftwareAttestation(string? format) =>
        string.Equals(format, AppAttestVerifier.Format, StringComparison.OrdinalIgnoreCase);

    /// <summary>The tenant's trust, read once.</summary>
    /// <remarks>
    /// The software allowance comes from the tenant's certificate POLICY, a document (ADR 1128), so reading it needs the
    /// storage — and it is read on every answer, like the root switches. Without a storage it reads OFF, the switch's own
    /// default: a trust built where the policy cannot be read admits no software key rather than guessing one.
    /// </remarks>
    public static async Task<AttestationTrust> ForTenantAsync(
        AlcifraDbContext db, Guid tenantId, IObjectStorageClient? storage = null, CancellationToken cancellationToken = default)
    {
        var allowed = await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.CertificateUnattestedAllowed).FirstOrDefaultAsync(cancellationToken);
        // The tenant filter scopes this to the ambient tenant, the one asked about.
        var disabled = await db.TenantDisabledAttestationRoots.Select(d => d.RootId).ToListAsync(cancellationToken);
        var roots = await db.TrustedAttestationRoots.AsNoTracking().Select(r => new { r.Id, r.Thumbprint, r.Name, r.Enabled }).ToListAsync(cancellationToken);
        return new AttestationTrust(
            allowed,
            roots.Where(r => r.Enabled && !disabled.Contains(r.Id)).Select(r => r.Thumbprint).ToHashSet(StringComparer.Ordinal),
            roots.ToDictionary(r => r.Thumbprint, r => r.Name, StringComparer.Ordinal))
        {
            SoftwareAllowed = storage is not null && await SoftwareAllowedAsync(db, storage, cancellationToken),
        };
    }

    /// <summary>The software allowance as the tenant's policy document states it NOW; false when none was saved.</summary>
    /// <remarks>The bytes are parsed here and never leave the process (the policy is answered as fields, ADR 0936).</remarks>
    private static async Task<bool> SoftwareAllowedAsync(AlcifraDbContext db, IObjectStorageClient storage, CancellationToken cancellationToken)
    {
        var document = await db.Documents
            .Where(d => db.MaskVersions.Any(v => v.Id == d.MaskVersionId && v.MaskId == WellKnownMaskIds.CertificatePolicy))
            .OrderBy(d => d.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (document is null
            || await CurrentVersion.ResolveAsync(db.DocumentVersions, document.Id, document.CurrentVersionId, cancellationToken) is not { } version)
        {
            return false;
        }

        await using var stream = await storage.GetObjectAsync(version.ObjectKey, cancellationToken);
        using var reader = new StreamReader(stream);
        return CertificatePolicy.FromJson(await reader.ReadToEndAsync(cancellationToken)).PhoneKeySoftwareAllowed;
    }

    /// <summary>
    /// The root the stored evidence of <paramref name="documentId"/> proves for <paramref name="leaf"/>, or null: verified
    /// again from <c>CertificateAttestations</c> against every root the installation knows (ADR 0963). Never throws, since it
    /// runs inside a document's save; evidence that no longer verifies says why at Warning, because its holder silently
    /// stops being addressed.
    /// </summary>
    public static async Task<string?> RootOfAsync(
        AlcifraDbContext db, Guid documentId, X509Certificate2 leaf, ILogger logger, CancellationToken cancellationToken = default)
    {
        var stored = await db.CertificateAttestations.AsNoTracking().FirstOrDefaultAsync(a => a.DocumentId == documentId, cancellationToken);
        if (stored is null)
        {
            return null;
        }

        // A software enrolment's row records its App Attest verdict, not a chain to a hardware root (ADR 1129): there is
        // nothing to re-walk, and the row's root stays empty. Whether it addresses its holder is the format rule's
        // question, asked at every reader answer (#2739, ADR 1154).
        if (IsSoftwareAttestation(stored.Format))
        {
            return null;
        }

        var verdict = await VerifyAsync(db, new AttestationEvidence(stored.Format, stored.AttestationCertificatePem, stored.IntermediateCertificatePem, stored.Slot), leaf, cancellationToken);
        if (!verdict.Verified)
        {
            logger.LogWarning(
                "The attestation stored for certificate document {DocumentId} does not verify ({Outcome}: {Reason}); the certificate is "
                + "treated as not attested", documentId, verdict.Outcome, verdict.Reason);
            return null;
        }

        return verdict.RootThumbprint;
    }

    /// <summary>Verifies evidence against every root the installation knows, switched on or not.</summary>
    public static async Task<AttestationVerdict> VerifyAsync(
        AlcifraDbContext db, AttestationEvidence evidence, X509Certificate2 leaf, CancellationToken cancellationToken = default)
    {
        var anchors = new List<AttestationAnchor>();
        foreach (var root in await db.TrustedAttestationRoots.AsNoTracking().ToListAsync(cancellationToken))
        {
            try
            {
                anchors.Add(new AttestationAnchor(root.Thumbprint, X509Certificate2.CreateFromPem(root.CertificatePem)));
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // Refused at upload; a row that does not parse anchors nothing.
            }
        }

        try
        {
            return VerifyAgainst(evidence, leaf, anchors);
        }
        finally
        {
            foreach (var anchor in anchors)
            {
                anchor.Certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// Verifies evidence against the given roots, switching to the verifier the evidence's format names (#2097, ADR 1121:
    /// <c>piv</c> and <c>android-key</c> today).
    /// </summary>
    public static AttestationVerdict VerifyAgainst(AttestationEvidence evidence, X509Certificate2 leaf, IReadOnlyList<AttestationAnchor> anchors)
    {
        var format = evidence.Format.ToLowerInvariant();
        if (format == PivAttestationVerifier.Format)
        {
            return PivAttestationVerifier.Verify(evidence, leaf, anchors, AttestationCatalogue.Intermediates);
        }

        if (format == AndroidKeyAttestationVerifier.Format)
        {
            return AndroidKeyAttestationVerifier.Verify(evidence, leaf, anchors, helpers: []);
        }

        return new AttestationVerdict(AttestationOutcome.Malformed,
            $"The attestation format '{evidence.Format}' is not one this installation verifies; it verifies "
            + $"'{PivAttestationVerifier.Format}' and '{AndroidKeyAttestationVerifier.Format}'.");
    }
}

/// <summary>A certificate's attestation as a tenant sees it.</summary>
public enum AttestationState
{
    /// <summary>Attested to a root the installation trusts and the tenant has not switched off.</summary>
    Attested,

    /// <summary>Attested, but to a root switched off for the installation or by the tenant.</summary>
    RootNotTrusted,

    /// <summary>No verified attestation: enrolled without one, or from a token that cannot attest.</summary>
    NotAttested,
}
