using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Presentation;

/// <summary>
/// The key's algorithm and size as people read it: <c>RSA 2048</c>, <c>EC P-256</c>, <c>EC P-384</c>, <c>X25519</c>
/// or a composite post-quantum key. Shared by the Key test report and the enrolled-keys listing.
/// </summary>
public static class CertificateKeyType
{
    private const string X25519Oid = "1.3.101.110";
    private const string MlKem768P256Oid = "1.3.6.1.5.5.7.6.59";
    private const string MlKem768X25519Oid = "1.3.6.1.5.5.7.6.58";
    private const string MlKem768Oid = "2.16.840.1.101.3.4.4.2";

    public static string Describe(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        try
        {
            using var rsa = certificate.GetRSAPublicKey();
            if (rsa is not null)
            {
                return $"RSA {rsa.KeySize}";
            }

            using var ecdsa = certificate.GetECDsaPublicKey();
            if (ecdsa is not null)
            {
                return $"EC {CurveName(ecdsa.ExportParameters(false).Curve, ecdsa.KeySize)}";
            }

            using var dh = certificate.GetECDiffieHellmanPublicKey();
            if (dh is not null)
            {
                return $"EC {CurveName(dh.ExportParameters(false).Curve, dh.KeySize)}";
            }
        }
        catch (CryptographicException)
        {
            // A key the runtime cannot load (an X25519 certificate, say) is still named by its OID below.
        }

        var oid = certificate.PublicKey.Oid;
        return oid.Value switch
        {
            X25519Oid => "X25519",
            MlKem768P256Oid => "ML-KEM-768 + P-256",
            MlKem768X25519Oid => "ML-KEM-768 + X25519",
            MlKem768Oid => "ML-KEM-768",
            _ => $"{oid.FriendlyName ?? "unknown"} ({oid.Value})",
        };
    }

    private static string CurveName(ECCurve curve, int keySize) =>
        curve.Oid?.FriendlyName switch
        {
            "nistP256" or "ECDSA_P256" or "ECDH_P256" => "P-256",
            "nistP384" or "ECDSA_P384" or "ECDH_P384" => "P-384",
            "nistP521" or "ECDSA_P521" or "ECDH_P521" => "P-521",
            { Length: > 0 } named => named,
            _ => curve.Oid?.Value ?? $"{keySize} bit",
        };
}
