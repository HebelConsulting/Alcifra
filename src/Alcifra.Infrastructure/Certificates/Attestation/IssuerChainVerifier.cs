using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Infrastructure.Certificates.Attestation;

/// <summary>
/// Rung 2 of the reader-key ladder (#2818, ADR 1172): ISSUER trust — the certificate chains to an issuer root the
/// installation trusts. Proves who issued the certificate; it does NOT prove the private key is on certified hardware,
/// so an issuer-trusted certificate is never "attested".
/// </summary>
/// <remarks>
/// The evidence is the chain the token itself carries: the issuer and root certificates are presented beside the leaf
/// (the D-TRUST card exposes both through PKCS#11). The chain is verified offline against the configured issuer roots —
/// signatures, validity dates and CA constraints by <see cref="X509Chain"/> — with no network fetch and no revocation
/// lookup.
/// </remarks>
public static class IssuerChainVerifier
{
    public const string Format = "issuer-chain";

    /// <summary>Verifies a presented chain against the issuer anchors; <c>Verified</c> carries the trusted root's thumbprint.</summary>
    public static AttestationVerdict Verify(AttestationEvidence evidence, X509Certificate2 leaf, IReadOnlyList<AttestationAnchor> issuerAnchors)
    {
        var presented = new X509Certificate2Collection();
        try
        {
            var pem = (evidence.AttestationCertificatePem ?? string.Empty) + "\n" + (evidence.IntermediateCertificatePem ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(pem))
            {
                presented.ImportFromPem(pem);
            }
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return new AttestationVerdict(AttestationOutcome.Malformed, "the presented issuer chain could not be read");
        }

        try
        {
            if (presented.Count == 0)
            {
                return new AttestationVerdict(AttestationOutcome.Malformed, "no issuer certificates were presented with the chain evidence");
            }

            var anchorCertificates = issuerAnchors.Select(a => a.Certificate).ToList();
            if (anchorCertificates.Count > 0 && ChainTo(leaf, presented, anchorCertificates) is { } trustedRoot)
            {
                var thumbprint = issuerAnchors.FirstOrDefault(a => a.Certificate.RawDataMemory.Span.SequenceEqual(trustedRoot.RawDataMemory.Span))?.Thumbprint
                    ?? AttestationCatalogue.Thumbprint(trustedRoot);
                return new AttestationVerdict(AttestationOutcome.Verified, "the chain reaches an issuer root this installation trusts", thumbprint);
            }

            // No trusted anchor matched: does the chain verify against the topmost presented self-signed certificate at
            // all? Then its root is simply not trusted here (an unknown root — the unattested switch may admit it).
            var presentedRoots = presented.Cast<X509Certificate2>().Where(c => c.Subject == c.Issuer).ToList();
            if (presentedRoots.Count > 0 && ChainTo(leaf, presented, presentedRoots) is { } presentedRoot)
            {
                return new AttestationVerdict(AttestationOutcome.RootUnknown,
                    $"the chain reaches '{presentedRoot.Subject}', which is not an issuer root this installation trusts");
            }

            return new AttestationVerdict(AttestationOutcome.SignatureInvalid,
                "the presented chain does not verify to its own root (a signature, a validity date or a CA constraint fails)");
        }
        finally
        {
            foreach (X509Certificate2 certificate in presented)
            {
                certificate.Dispose();
            }
        }
    }

    // Builds the chain offline against the given roots: signatures, validity dates and CA constraints checked; no
    // network fetch, no revocation lookup. Returns the topmost certificate when it is one of the roots.
    private static X509Certificate2? ChainTo(
        X509Certificate2 leaf, X509Certificate2Collection intermediates, IReadOnlyCollection<X509Certificate2> roots)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var root in roots)
        {
            chain.ChainPolicy.CustomTrustStore.Add(root);
        }

        chain.ChainPolicy.ExtraStore.AddRange(intermediates);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        if (!chain.Build(leaf) || chain.ChainElements.Count == 0)
        {
            return null;
        }

        var top = chain.ChainElements[^1].Certificate;
        return roots.Any(r => r.RawDataMemory.Span.SequenceEqual(top.RawDataMemory.Span)) ? top : null;
    }
}
