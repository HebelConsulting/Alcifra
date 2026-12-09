extern alias BouncyCastleCryptography;

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Infrastructure.Certificates;

namespace Alcifra.UnitTests.Certificates;

// The two ML-KEM recipient shapes (ADR 1139): pure per RFC 9935 (id-alg-ml-kem-768, the 1184-byte encapsulation key
// raw in SubjectPublicKeyInfo) and hybrid per draft-ietf-lamps-pq-composite-kem-24 (1.3.6.1.5.5.7.6.58, the
// encapsulation key followed by the 32-byte X25519 key). The certificates are DER built from REAL ML-KEM keys, so the
// model is proven against the sizes the standards define rather than against invented bytes.
public class MlKemCertificateTests
{
    private static readonly string EcdsaSha256 = "1.2.840.10045.4.3.2";   // ecdsa-with-SHA256

    [Fact]
    public void The_pure_shape_reads_rfc_9935s_raw_encapsulation_key()
    {
        var encapsulationKey = MlKem768PublicKey();
        using var certificate = Certificate(EnvelopeKeys.MlKem768Oid, encapsulationKey);

        Assert.True(EnvelopeKeys.IsMlKem(certificate));
        Assert.False(EnvelopeKeys.IsMlKemHybrid(certificate));

        var keys = MlKemCertificateKeys.TryRead(certificate);
        Assert.NotNull(keys);
        Assert.Equal(MlKemCertificateKind.PureMlKem768, keys!.Kind);
        Assert.Equal(encapsulationKey, keys.MlKemPublicKey);
        Assert.Null(keys.SecondHalfPublicKey);
    }

    [Fact]
    public void The_hybrid_shape_reads_the_composite_drafts_concatenation()
    {
        var encapsulationKey = MlKem768PublicKey();
        var x25519 = RandomNumberGenerator.GetBytes(MlKemCertificateKeys.X25519PublicKeyBytes);
        using var certificate = Certificate(EnvelopeKeys.MlKem768X25519Oid, [.. encapsulationKey, .. x25519]);

        Assert.True(EnvelopeKeys.IsMlKemHybrid(certificate));
        Assert.False(EnvelopeKeys.IsMlKem(certificate));

        var keys = MlKemCertificateKeys.TryRead(certificate);
        Assert.NotNull(keys);
        Assert.Equal(MlKemCertificateKind.HybridMlKem768X25519, keys!.Kind);
        Assert.Equal(encapsulationKey, keys.MlKemPublicKey);
        Assert.Equal(x25519, keys.SecondHalfPublicKey);
    }

    [Fact]
    public void The_P256_composite_shape_reads_the_drafts_concatenation()
    {
        var encapsulationKey = MlKem768PublicKey();
        var point = P256Point();
        using var certificate = Certificate(EnvelopeKeys.MlKem768P256Oid, [.. encapsulationKey, .. point]);

        Assert.True(EnvelopeKeys.IsMlKemP256(certificate));
        Assert.False(EnvelopeKeys.IsMlKem(certificate));
        Assert.False(EnvelopeKeys.IsMlKemHybrid(certificate));

        var keys = MlKemCertificateKeys.TryRead(certificate);
        Assert.NotNull(keys);
        Assert.Equal(MlKemCertificateKind.HybridMlKem768P256, keys!.Kind);
        Assert.Equal(encapsulationKey, keys.MlKemPublicKey);
        Assert.Equal(point, keys.SecondHalfPublicKey);
    }

    [Fact]
    public void A_malformed_key_is_not_a_recipient()
    {
        // The OID right, the sizes wrong: refused rather than sliced into nonsense.
        using var certificate = Certificate(EnvelopeKeys.MlKem768Oid, RandomNumberGenerator.GetBytes(32));
        Assert.Null(MlKemCertificateKeys.TryRead(certificate));

        using var hybrid = Certificate(EnvelopeKeys.MlKem768X25519Oid, RandomNumberGenerator.GetBytes(MlKemCertificateKeys.MlKem768EncapsulationKeyBytes));
        Assert.Null(MlKemCertificateKeys.TryRead(hybrid));

        using var p256 = Certificate(EnvelopeKeys.MlKem768P256Oid, RandomNumberGenerator.GetBytes(MlKemCertificateKeys.MlKem768EncapsulationKeyBytes + MlKemCertificateKeys.X25519PublicKeyBytes));
        Assert.Null(MlKemCertificateKeys.TryRead(p256));
    }

    /// <summary>A real P-256 public key, as the draft pins it: the X9.62 uncompressed point, 65 raw octets.</summary>
    private static byte[] P256Point()
    {
        var curve = BouncyCastleCryptography::Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetByName("secp256r1");
        var domain = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H);
        var generator = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Generators.ECKeyPairGenerator();
        generator.Init(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.ECKeyGenerationParameters(domain,
            new BouncyCastleCryptography::Org.BouncyCastle.Security.SecureRandom()));
        var pair = generator.GenerateKeyPair();
        return ((BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.ECPublicKeyParameters)pair.Public)
            .Q.GetEncoded(false);
    }

    /// <summary>
    /// A real ML-KEM-768 encapsulation key, from BouncyCastle's MANAGED implementation: System's <c>MLKem</c> is
    /// platform-backed and throws PlatformNotSupported on macOS (measured 2026-12-06), which is why the design carries
    /// BouncyCastle for everything KEM.
    /// </summary>
    private static byte[] MlKem768PublicKey()
    {
        var generator = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Generators.MLKemKeyPairGenerator();
        generator.Init(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemKeyGenerationParameters(
            new BouncyCastleCryptography::Org.BouncyCastle.Security.SecureRandom(),
            BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemParameters.ml_kem_768));
        return ((BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPublicKeyParameters)generator
            .GenerateKeyPair().Public).GetEncoded();
    }

    // A minimal DER certificate whose SubjectPublicKeyInfo carries the given algorithm and raw key — signed for real
    // (ecdsa-with-SHA256) so the loader accepts it; nothing else here is asserted about the certificate.
    private static X509Certificate2 Certificate(string spkiOid, byte[] keyBytes)
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = Name();

        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                tbs.WriteInteger(2);   // v3
            }

            tbs.WriteInteger(RandomNumberGenerator.GetInt32(1, int.MaxValue));
            WriteAlgorithm(tbs, EcdsaSha256);
            tbs.WriteEncodedValue(name);
            using (tbs.PushSequence())
            {
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(-1));
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddYears(1));
            }

            tbs.WriteEncodedValue(name);
            using (tbs.PushSequence())
            {
                WriteAlgorithm(tbs, spkiOid);
                tbs.WriteBitString(keyBytes);
            }
        }

        var tbsBytes = tbs.Encode();
        var signature = signingKey.SignData(tbsBytes, HashAlgorithmName.SHA256);

        var certificate = new AsnWriter(AsnEncodingRules.DER);
        using (certificate.PushSequence())
        {
            certificate.WriteEncodedValue(tbsBytes);
            WriteAlgorithm(certificate, EcdsaSha256);
            certificate.WriteBitString(signature);
        }

        return X509CertificateLoader.LoadCertificate(certificate.Encode());
    }

    private static void WriteAlgorithm(AsnWriter writer, string oid)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(oid);
        }
    }

    private static byte[] Name()
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSetOf())
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier("2.5.4.3");   // CN
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, "ML-KEM test");
            }
        }

        return writer.Encode();
    }
}
