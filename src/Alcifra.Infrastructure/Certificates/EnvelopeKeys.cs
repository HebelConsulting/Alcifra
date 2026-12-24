using System.Security.Cryptography;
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

    /// <summary>The <c>id-alg-ml-kem-768</c> subject-public-key algorithm (RFC 9935), parameters absent.</summary>
    public const string MlKem768Oid = "2.16.840.1.101.3.4.4.2";

    /// <summary>The composite <c>id-MLKEM768-X25519-SHA3-256</c> algorithm
    /// (draft-ietf-lamps-pq-composite-kem-24), parameters absent.</summary>
    public const string MlKem768X25519Oid = "1.3.6.1.5.5.7.6.58";

    /// <summary>Whether the certificate carries a PURE ML-KEM-768 key (ADR 1139): a KEM, no platform key type.</summary>
    public static bool IsMlKem(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, MlKem768Oid, StringComparison.Ordinal);

    /// <summary>Whether the certificate carries the composite MLKEM768-X25519 key (ADR 1139).</summary>
    public static bool IsMlKemHybrid(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, MlKem768X25519Oid, StringComparison.Ordinal);

    /// <summary>The composite <c>id-MLKEM768-ECDH-P256-SHA3-256</c> algorithm
    /// (draft-ietf-lamps-pq-composite-kem-24, #2710), parameters absent.</summary>
    public const string MlKem768P256Oid = "1.3.6.1.5.5.7.6.59";

    /// <summary>Whether the certificate carries the composite MLKEM768 + P-256 key (#2710).</summary>
    public static bool IsMlKemP256(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, MlKem768P256Oid, StringComparison.Ordinal);

    /// <summary>Whether the certificate carries an ML-KEM half in any of the three shapes (ADR 1139, ADR 1253).</summary>
    public static bool CarriesMlKem(X509Certificate2 certificate) =>
        IsMlKem(certificate) || IsMlKemHybrid(certificate) || IsMlKemP256(certificate);

    /// <summary>Whether a stored certificate PEM carries an ML-KEM half; an unreadable PEM answers false.</summary>
    public static bool CarriesMlKem(string certificatePem)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(certificatePem);
            return CarriesMlKem(certificate);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return false;
        }
    }
}
