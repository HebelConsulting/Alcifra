using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;

namespace Alcifra.ApiClient.Offline;

/// <summary>Signature algorithms admitted for offline-signing batches (ADR 1230).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OfflineSignatureAlgorithm>))]
public enum OfflineSignatureAlgorithm
{
    [JsonStringEnumMemberName("ecdsa-sha256")]
    EcdsaSha256,

    [JsonStringEnumMemberName("ecdsa-sha384")]
    EcdsaSha384,

    [JsonStringEnumMemberName("rsa-sha256")]
    RsaSha256,
}

/// <summary>
/// The raw-signature primitive for offline write-back (ADR 1230): ECDSA P-256/P-384 with DER signatures and RSA
/// PKCS#1 v1.5. It is deliberately separate from CMS/envelope operations — an offline-signing key never decrypts.
/// </summary>
public static class OfflineSignature
{
    /// <summary>The algorithm a signing certificate's key supports, or a named refusal for a non-signing or odd key.</summary>
    public static OfflineSignatureAlgorithm AlgorithmFor(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (IsX25519(certificate))
        {
            throw new OfflineSigningException("An X25519 key can only agree a key and cannot sign.");
        }

        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return rsa.KeySize >= 2048
                ? OfflineSignatureAlgorithm.RsaSha256
                : throw new OfflineSigningException($"An offline-signing RSA key must be at least 2048 bits; this one is {rsa.KeySize}.");
        }

        using var ecdsa = certificate.GetECDsaPublicKey();
        return ecdsa?.KeySize switch
        {
            256 => OfflineSignatureAlgorithm.EcdsaSha256,
            384 => OfflineSignatureAlgorithm.EcdsaSha384,
            { } bits when bits > 0 => throw new OfflineSigningException($"An offline-signing ECDSA key must be P-256 or P-384; this one is {bits} bits."),
            _ => throw new OfflineSigningException("The certificate's key is not a signing-capable RSA or ECDSA key."),
        };
    }

    /// <summary>Signs <paramref name="data"/> with the certificate's private key (software hosts and tests).</summary>
    public static byte[] Sign(X509Certificate2 certificate, OfflineSignatureAlgorithm algorithm, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(data);
        if (!Matches(certificate, algorithm))
        {
            throw new OfflineSigningException($"The certificate's key does not match {algorithm}.");
        }

        return algorithm switch
        {
            OfflineSignatureAlgorithm.EcdsaSha256 => SignEcdsa(certificate, HashAlgorithmName.SHA256, data),
            OfflineSignatureAlgorithm.EcdsaSha384 => SignEcdsa(certificate, HashAlgorithmName.SHA384, data),
            OfflineSignatureAlgorithm.RsaSha256 => SignRsa(certificate, data),
            _ => throw new OfflineSigningException($"The signature algorithm '{algorithm}' is not supported."),
        };
    }

    /// <summary>Verifies a signature with the certificate's public key; false for a wrong signature or a mismatched key.</summary>
    public static bool Verify(X509Certificate2 certificate, OfflineSignatureAlgorithm algorithm, byte[] data, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(signature);
        if (!Matches(certificate, algorithm))
        {
            return false;
        }

        try
        {
            return algorithm switch
            {
                OfflineSignatureAlgorithm.EcdsaSha256 => VerifyEcdsa(certificate, HashAlgorithmName.SHA256, data, signature),
                OfflineSignatureAlgorithm.EcdsaSha384 => VerifyEcdsa(certificate, HashAlgorithmName.SHA384, data, signature),
                OfflineSignatureAlgorithm.RsaSha256 => VerifyRsa(certificate, data, signature),
                _ => false,
            };
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    public static bool Matches(X509Certificate2 certificate, OfflineSignatureAlgorithm algorithm)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        try
        {
            return AlgorithmFor(certificate) == algorithm;
        }
        catch (OfflineSigningException)
        {
            return false;
        }
    }

    private static byte[] SignEcdsa(X509Certificate2 certificate, HashAlgorithmName hash, byte[] data)
    {
        using var key = certificate.GetECDsaPrivateKey() ?? throw new OfflineSigningException("The signing certificate carries no ECDSA private key.");
        return key.SignData(data, hash, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static bool VerifyEcdsa(X509Certificate2 certificate, HashAlgorithmName hash, byte[] data, byte[] signature)
    {
        using var key = certificate.GetECDsaPublicKey();
        return key is not null && key.VerifyData(data, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static byte[] SignRsa(X509Certificate2 certificate, byte[] data)
    {
        using var key = certificate.GetRSAPrivateKey() ?? throw new OfflineSigningException("The signing certificate carries no RSA private key.");
        return key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static bool VerifyRsa(X509Certificate2 certificate, byte[] data, byte[] signature)
    {
        using var key = certificate.GetRSAPublicKey();
        return key is not null && key.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    // X25519 is key agreement only (RFC 8410): no platform key getter answers for it, but its algorithm identifier does.
    private static bool IsX25519(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, "1.3.101.110", StringComparison.Ordinal);
}
