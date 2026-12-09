using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Infrastructure.Certificates;

/// <summary>Which ML-KEM shape a recipient certificate carries (ADR 1139).</summary>
public enum MlKemCertificateKind
{
    /// <summary><c>id-alg-ml-kem-768</c> (RFC 9935): the 1184-byte encapsulation key alone.</summary>
    PureMlKem768,

    /// <summary><c>id-MLKEM768-X25519-SHA3-256</c> (draft-ietf-lamps-pq-composite-kem-24): the encapsulation key
    /// followed by the 32-byte X25519 key.</summary>
    HybridMlKem768X25519,

    /// <summary><c>id-MLKEM768-ECDH-P256-SHA3-256</c> (#2710): the encapsulation key followed by the 65-byte
    /// UNCOMPRESSED P-256 point.</summary>
    HybridMlKem768P256,
}

/// <summary>
/// The ML-KEM public keys a certificate carries (ADR 1139), read from its own SubjectPublicKeyInfo — the ONE reading,
/// as <see cref="EnvelopeKeys"/> is for the kinds. No ASN.1 is written here: the SPKI's BIT STRING is the raw
/// concatenation the two specifications define (RFC 9935, §4; the composite draft's §4), so the model is lengths and
/// spans, checked once.
/// </summary>
public sealed record MlKemCertificateKeys(MlKemCertificateKind Kind, byte[] MlKemPublicKey, byte[]? SecondHalfPublicKey)
{
    /// <summary>ML-KEM-768's encapsulation key size (FIPS 203): 1184 bytes, unwrapped in the SPKI.</summary>
    public const int MlKem768EncapsulationKeyBytes = 1184;

    /// <summary>The RFC 7748 X25519 public key size.</summary>
    public const int X25519PublicKeyBytes = 32;

    /// <summary>The P-256 half's public key size: the X9.62 uncompressed point (0x04 || X || Y).</summary>
    public const int P256PublicKeyBytes = 65;

    /// <summary>The certificate's ML-KEM keys, or null when it carries neither shape (or a malformed one).</summary>
    public static MlKemCertificateKeys? TryRead(X509Certificate2 certificate)
    {
        var raw = certificate.PublicKey.EncodedKeyValue.RawData;
        return certificate.PublicKey.Oid.Value switch
        {
            EnvelopeKeys.MlKem768Oid when raw.Length == MlKem768EncapsulationKeyBytes =>
                new MlKemCertificateKeys(MlKemCertificateKind.PureMlKem768, raw, null),
            EnvelopeKeys.MlKem768X25519Oid when raw.Length == MlKem768EncapsulationKeyBytes + X25519PublicKeyBytes =>
                new MlKemCertificateKeys(
                    MlKemCertificateKind.HybridMlKem768X25519,
                    raw[..MlKem768EncapsulationKeyBytes],
                    raw[MlKem768EncapsulationKeyBytes..]),
            EnvelopeKeys.MlKem768P256Oid when raw.Length == MlKem768EncapsulationKeyBytes + P256PublicKeyBytes =>
                new MlKemCertificateKeys(
                    MlKemCertificateKind.HybridMlKem768P256,
                    raw[..MlKem768EncapsulationKeyBytes],
                    raw[MlKem768EncapsulationKeyBytes..]),
            _ => null,
        };
    }
}
