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

    /// <summary>Whether the tenant's certificate policy admits issuer-trusted certificates (rung 2, #2818, ADR 1172).</summary>
    public bool IssuerTrustedAllowed { get; init; }

    /// <summary>
    /// Stage 3 of the post-quantum reader retirement (#2738, ADR 1253): when true, a SOFTWARE reader certificate — one
    /// whose App Attest verdict is its evidence — is addressed only while its key carries an ML-KEM half. Hardware-token
    /// readers (PIV, Android keystore, and the unattested class) are never filtered by this switch, and certificates
    /// already holding content keep opening it.
    /// </summary>
    public bool SoftwareCompositeOnly { get; init; }

    /// <summary>The enabled issuer roots (Kind = issuer) the tenant has not switched off (#2818).</summary>
    public IReadOnlySet<string> IssuerRoots { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The state a certificate is in for this tenant: attested to a trusted root (rung 1); issuer-trusted where its chain
    /// reaches a trusted issuer root and the tenant allows issuer-trusted certificates (rung 2, never attested); or, for
    /// a software key whose App Attest proof verified at enrolment (<paramref name="format"/> is
    /// <see cref="AppAttestVerifier.Format"/>), attested while the tenant allows software keys.
    /// </summary>
    public AttestationState StateOf(string? rootThumbprint, string? format = null) =>
        rootThumbprint is not null
            ? TrustedRoots.Contains(rootThumbprint) ? AttestationState.Attested
            : IssuerRoots.Contains(rootThumbprint) ? (IssuerTrustedAllowed ? AttestationState.IssuerTrusted : AttestationState.RootNotTrusted)
            : AttestationState.RootNotTrusted
            : IsSoftwareAttestation(format) && SoftwareAllowed ? AttestationState.Attested
            : AttestationState.NotAttested;

    /// <summary>
    /// Whether a certificate in this state addresses its holder: attested, issuer-trusted (its own rung), or the tenant
    /// accepting the rest (ADR 0963). The unattested switch admits a certificate with NO EVIDENCE — a token that cannot
    /// attest, an unknown root, and the post-quantum software certificate alike. It no longer admits an App Attest
    /// software key: that verdict IS evidence, and a software key answers only to its own rung (#2738 decision
    /// 2026-12-11, ADR 1158). A tenant that switched <see cref="SoftwareCompositeOnly"/> on addresses a software key
    /// only when its certificate carries an ML-KEM half (ADR 1253); hardware-token readers are untouched.
    /// </summary>
    public bool Addresses(string? rootThumbprint, string? format = null, bool carriesMlKem = false) =>
        !(SoftwareCompositeOnly && IsSoftwareAttestation(format) && !carriesMlKem)
        && (StateOf(rootThumbprint, format) is AttestationState.Attested or AttestationState.IssuerTrusted
            || (UnattestedAllowed && !IsSoftwareAttestation(format)));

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
        var tenantSettings = await db.Tenants.Where(t => t.Id == tenantId)
            .Select(t => new { t.CertificateUnattestedAllowed, t.CertificateSoftwareCompositeOnly })
            .FirstOrDefaultAsync(cancellationToken);
        var allowed = tenantSettings?.CertificateUnattestedAllowed ?? false;
        var softwareCompositeOnly = tenantSettings?.CertificateSoftwareCompositeOnly ?? false;
        // The tenant filter scopes this to the ambient tenant, the one asked about.
        var disabled = await db.TenantDisabledAttestationRoots.Select(d => d.RootId).ToListAsync(cancellationToken);
        var roots = await db.TrustedAttestationRoots.AsNoTracking().Select(r => new { r.Id, r.Thumbprint, r.Name, r.Enabled, r.Kind }).ToListAsync(cancellationToken);
        var policy = storage is null ? (Software: false, IssuerTrusted: false) : await PolicyFlagsAsync(db, storage, cancellationToken);
        return new AttestationTrust(
            allowed,
            roots.Where(r => r.Kind != TrustedAttestationRootIssuer && r.Enabled && !disabled.Contains(r.Id)).Select(r => r.Thumbprint).ToHashSet(StringComparer.Ordinal),
            roots.ToDictionary(r => r.Thumbprint, r => r.Name, StringComparer.Ordinal))
        {
            SoftwareAllowed = policy.Software,
            IssuerTrustedAllowed = policy.IssuerTrusted,
            SoftwareCompositeOnly = softwareCompositeOnly,
            IssuerRoots = roots.Where(r => r.Kind == TrustedAttestationRootIssuer && r.Enabled && !disabled.Contains(r.Id)).Select(r => r.Thumbprint).ToHashSet(StringComparer.Ordinal),
        };
    }

    // The issuer-kind marker of Alcifra.Domain.Certificates.TrustedAttestationRoot.IssuerKind, kept here so the
    // Infrastructure project reads a plain constant beside the queries.
    private const string TrustedAttestationRootIssuer = "issuer";

    /// <summary>The policy flags as the tenant's policy document states them NOW; false when none was saved.</summary>
    /// <remarks>The bytes are parsed here and never leave the process (the policy is answered as fields, ADR 0936).</remarks>
    private static async Task<(bool Software, bool IssuerTrusted)> PolicyFlagsAsync(AlcifraDbContext db, IObjectStorageClient storage, CancellationToken cancellationToken)
    {
        var document = await db.Documents
            .Where(d => db.MaskVersions.Any(v => v.Id == d.MaskVersionId && v.MaskId == WellKnownMaskIds.CertificatePolicy))
            .OrderBy(d => d.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (document is null
            || await CurrentVersion.ResolveAsync(db.DocumentVersions, document.Id, document.CurrentVersionId, cancellationToken) is not { } version)
        {
            return (false, false);
        }

        await using var stream = await storage.GetObjectAsync(version.ObjectKey, cancellationToken);
        using var reader = new StreamReader(stream);
        var policy = CertificatePolicy.FromJson(await reader.ReadToEndAsync(cancellationToken));
        return (policy.PhoneKeySoftwareAllowed, policy.IssuerTrustedAllowed);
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
        var issuerAnchors = new List<AttestationAnchor>();
        var issuerEvidence = string.Equals(evidence.Format, IssuerChainVerifier.Format, StringComparison.OrdinalIgnoreCase);
        foreach (var root in await db.TrustedAttestationRoots.AsNoTracking().ToListAsync(cancellationToken))
        {
            try
            {
                // Rung 1's verifiers end only at attestation roots; rung 2's chain only at issuer roots (#2818).
                if ((root.Kind == TrustedAttestationRootIssuer) == issuerEvidence)
                {
                    var anchor = new AttestationAnchor(root.Thumbprint, X509Certificate2.CreateFromPem(root.CertificatePem));
                    (issuerEvidence ? issuerAnchors : anchors).Add(anchor);
                }
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // Refused at upload; a row that does not parse anchors nothing.
            }
        }

        try
        {
            return issuerEvidence
                ? IssuerChainVerifier.Verify(evidence, leaf, issuerAnchors)
                : VerifyAgainst(evidence, leaf, anchors);
        }
        finally
        {
            foreach (var anchor in anchors.Concat(issuerAnchors))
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

    /// <summary>Issuer-trusted (rung 2, #2818, ADR 1172): the chain reaches a trusted issuer root and the tenant allows
    /// issuer-trusted certificates. NEVER attested: issuer trust proves who issued the certificate, not that the key
    /// is on certified hardware.</summary>
    IssuerTrusted,

    /// <summary>Attested, but to a root switched off for the installation or by the tenant — or an issuer root so
    /// switched.</summary>
    RootNotTrusted,

    /// <summary>No verified attestation: enrolled without one, or from a token that cannot attest.</summary>
    NotAttested,
}
