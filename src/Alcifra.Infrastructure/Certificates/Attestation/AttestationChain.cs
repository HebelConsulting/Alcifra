using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Infrastructure.Certificates.Attestation;

/// <summary>
/// Walking an attestation chain to a known root (#1790/#2097, ADRs 0963/1121), the same for every evidence format.
/// </summary>
/// <remarks>
/// <b>Why not <see cref="X509Chain"/>.</b> An attestation chain is not a TLS chain: a manufacturer's attestation certificate need
/// not carry the CA flags a chain builder insists on, and the platform's builder differs between the server (Linux) and a
/// developer's machine, so the same evidence could verify on one and not the other. What attestation needs is narrower
/// and exact: the issuer's name matches and the issuer's key made the signature over the to-be-signed bytes.
/// </remarks>
internal static class AttestationChain
{
    // A token's chain is three or four certificates; anything longer is not one, and the walk must end.
    private const int MaximumDepth = 6;

    /// <summary>
    /// From the attested certificate up: a root that signed the current certificate ends it; otherwise an intermediate
    /// that did continues it. A certificate NAMING a known issuer whose signature does not verify is tampering, not an
    /// unknown root.
    /// </summary>
    public static AttestationVerdict Walk(X509Certificate2 current, IReadOnlyList<X509Certificate2> pool, IReadOnlyList<AttestationAnchor> roots)
    {
        for (var depth = 0; depth < MaximumDepth; depth++)
        {
            var named = false;
            foreach (var root in roots)
            {
                if (current.IssuerName.RawData.AsSpan().SequenceEqual(root.Certificate.SubjectName.RawData))
                {
                    named = true;
                    if (CertificateSignature.IsSignedBy(current, root.Certificate))
                    {
                        return new(AttestationOutcome.Verified, $"Attested to {root.Certificate.Subject}.", root.Thumbprint);
                    }
                }
            }

            var next = pool.FirstOrDefault(c => !ReferenceEquals(c, current) && CertificateSignature.IsSignedBy(current, c));
            if (next is null)
            {
                named |= pool.Any(c => current.IssuerName.RawData.AsSpan().SequenceEqual(c.SubjectName.RawData));
                return named
                    ? new(AttestationOutcome.SignatureInvalid, $"The certificate '{current.Subject}' names its issuer, but the issuer's key did not sign it.")
                    : new(AttestationOutcome.RootUnknown, $"The attestation chain ends at '{current.Issuer}', which is not an attestation root this installation knows.");
            }

            current = next;
        }

        return new(AttestationOutcome.Malformed, "The attestation chain is longer than any token's.");
    }
}
