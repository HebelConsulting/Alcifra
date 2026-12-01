using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Infrastructure.Certificates;

/// <summary>
/// Whether an envelope can be addressed to a certificate's key, and of which kind (#1905, ADR 1120).
/// </summary>
/// <remarks>
/// <para>
/// <b>The platform's key getters answer for RSA and the NIST curves only.</b> An X25519 certificate (RFC 8410) returns
/// null from <c>GetRSAPublicKey</c>, <c>GetECDsaPublicKey</c> and <c>GetECDiffieHellmanPublicKey</c> alike — there is no
/// platform key type to load — so every question asked by loading the key would answer "not a recipient", while a CMS
/// envelope HAS been addressable to it since RFC 8418 (#1905: the encryption service, the messenger client and both
/// clients' openers).
/// </para>
/// <para>
/// The certificate's algorithm identifier is the honest reading for that third kind, and it is read in one place: two
/// readers of the same OID in two spellings is how one of them comes to be forgotten.
/// </para>
/// </remarks>
public static class EnvelopeKeys
{
    /// <summary>The id-X25519 subject-public-key algorithm (RFC 8410, §4), parameters absent.</summary>
    public const string X25519Oid = "1.3.101.110";

    /// <summary>Whether the certificate's key is X25519: key agreement only, and no platform key type to ask for.</summary>
    public static bool IsX25519(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, X25519Oid, StringComparison.Ordinal);
}
