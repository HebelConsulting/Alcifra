using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.TestSupport;

/// <summary>
/// A certificate whose public key is X25519 (RFC 8410), built from the algorithm identifier (#1905, ADR 1120).
/// </summary>
/// <remarks>
/// <b>The platform has no X25519 key type, so the ordinary helpers cannot make one.</b> A
/// <see cref="CertificateRequest"/> built over a key, or a self-signed certificate, needs a private key; X25519 exists
/// here only as the 32 octets a certificate carries. So the subject public key is constructed as bytes — the raw key
/// in an OCTET STRING inside the SPKI's BIT STRING, parameters absent — and the certificate is issued by a throwaway
/// authority, which is also the only shape a PIV token can produce for a key-agreement key.
/// </remarks>
public static class TestX25519Certificate
{
    /// <summary>The id-X25519 subject-public-key algorithm (RFC 8410 §4).</summary>
    public const string Oid = "1.3.101.110";

    /// <summary>An X25519 subject public key over 32 octets — random unless given, and never with a private half.</summary>
    public static PublicKey PublicKey(byte[]? raw = null)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.WriteOctetString(raw ?? RandomNumberGenerator.GetBytes(32));

        // Parameters absent (RFC 8410 §4): the null parameters are what .NET encodes it as.
        return new PublicKey(new Oid(Oid), parameters: null!, new AsnEncodedData(writer.Encode()));
    }

    /// <summary>
    /// A certificate carrying <paramref name="publicKey"/> (a fresh one when omitted), issued by a throwaway authority.
    /// </summary>
    /// <param name="email">The holder's address as the e-mail SAN, which an unset certificate policy asks for (ADR 0971).</param>
    public static X509Certificate2 Create(string subject = "CN=Test X25519", PublicKey? publicKey = null, string? email = null)
    {
        publicKey ??= PublicKey();

        using var authorityKey = RSA.Create(2048);
        using var authority = new CertificateRequest("CN=Test X25519 Authority", authorityKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(2));

        var request = new CertificateRequest(new X500DistinguishedName(subject), publicKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyAgreement, critical: false));
        if (email is { Length: > 0 })
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddEmailAddress(email);
            request.CertificateExtensions.Add(san.Build());
        }

        // Signed by the authority's key while CARRYING the X25519 key: the issuer's generator signs, the request states
        // the subject key — the split a token's attestation makes.
        return request.Create(
            authority.SubjectName,
            X509SignatureGenerator.CreateForRSA(authorityKey, RSASignaturePadding.Pkcs1),
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(1),
            RandomNumberGenerator.GetBytes(8));
    }
}
