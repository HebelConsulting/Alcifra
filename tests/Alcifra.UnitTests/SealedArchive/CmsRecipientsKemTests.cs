extern alias BouncyCastleCryptography;

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Infrastructure.Certificates;
using Alcifra.SealedArchive;
using Asn1 = BouncyCastleCryptography::Org.BouncyCastle.Asn1;
using Cms = BouncyCastleCryptography::Org.BouncyCastle.Asn1.Cms;
using X509 = BouncyCastleCryptography::Org.BouncyCastle.Asn1.X509;

namespace Alcifra.UnitTests.SealedArchive;

// The "needs re-seal" comparison must SEE every recipient an envelope names (core #2623, ADR 1139): RFC 9629's KEM
// recipients travel in the OtherRecipientInfo arm, which the platform's EnvelopedCms refuses to decode at all — an
// envelope the platform refuses would otherwise read as "addressed to nobody", and the re-seal advice would be wrong.
public class CmsRecipientsKemTests
{
    [Fact]
    public void A_KEM_recipient_is_a_recipient()
    {
        using var certificate = Certificate(EnvelopeKeys.MlKem768Oid, MlKem768PublicKey());
        var cms = KemEnvelope(certificate);

        var recipients = CmsRecipients.Of(cms);

        var found = Assert.Single(recipients);
        Assert.True(found.Is(certificate));
        Assert.True(CmsRecipients.AddressedToExactly(recipients, [certificate]));
        Assert.False(CmsRecipients.AddressedToExactly(recipients, [Certificate(EnvelopeKeys.MlKem768Oid, MlKem768PublicKey())]));
    }

    [Fact]
    public void A_KEM_recipient_with_an_unpadded_serial_is_still_a_recipient()
    {
        // The two spellings diverge for a serial whose top nibble is zero: the platform pads each byte to two hex
        // digits, a BigInteger drops the leading zero — 1 in 8 random serials, which is how this flaked on the pool
        // runner while passing on the Mac (2026-12-07).
        using var certificate = Certificate(EnvelopeKeys.MlKem768Oid, MlKem768PublicKey(), serial: 0x0A3B);

        var recipients = CmsRecipients.Of(KemEnvelope(certificate));

        var found = Assert.Single(recipients);
        Assert.True(found.Is(certificate));
    }

    // The CMS: one id-ori-kem recipient, addressed by issuer and serial — the shape the sealer writes (Messenger #54).
    private static byte[] KemEnvelope(X509Certificate2 certificate)
    {
        var parsed = new BouncyCastleCryptography::Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(certificate.RawData);
        var random = new BouncyCastleCryptography::Org.BouncyCastle.Security.SecureRandom();
        var kem = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Kems.MLKemEncapsulator(
            BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemParameters.ml_kem_768);
        kem.Init(BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPublicKeyParameters.FromEncoding(
            BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemParameters.ml_kem_768,
            MlKemCertificateKeys.TryRead(certificate)!.MlKemPublicKey));
        var kemct = new byte[kem.EncapsulationLength];
        var secret = new byte[kem.SecretLength];
        kem.Encapsulate(kemct, 0, kemct.Length, secret, 0, secret.Length);

        var wrapAlg = new X509::AlgorithmIdentifier(new Asn1::DerObjectIdentifier("2.16.840.1.101.3.4.1.45"));
        var contentKey = RandomNumberGenerator.GetBytes(32);
        var hkdf = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Generators.HkdfBytesGenerator(
            new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Digests.Sha256Digest());
        hkdf.Init(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.HkdfParameters(secret, null,
            new Asn1::DerSequence(wrapAlg, Asn1::DerInteger.ValueOf(32)).GetEncoded(Asn1::Asn1Encodable.Der)));
        var kek = new byte[32];
        hkdf.GenerateBytes(kek, 0, kek.Length);
        var wrap = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Engines.AesWrapEngine();
        wrap.Init(true, new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.KeyParameter(kek));
        var wrapped = wrap.Wrap(contentKey, 0, contentKey.Length);

        var info = new Cms::KemRecipientInfo(
            new Cms::RecipientIdentifier(new Cms::IssuerAndSerialNumber(parsed.IssuerDN, parsed.SerialNumber)),
            new X509::AlgorithmIdentifier(new Asn1::DerObjectIdentifier(EnvelopeKeys.MlKem768Oid)),
            new Asn1::DerOctetString(kemct),
            new X509::AlgorithmIdentifier(new Asn1::DerObjectIdentifier("1.2.840.113549.1.9.16.3.28")),
            Asn1::DerInteger.ValueOf(32), null, wrapAlg, new Asn1::DerOctetString(wrapped));
        var ori = new Cms::OtherRecipientInfo(new Asn1::DerObjectIdentifier("1.2.840.113549.1.9.16.13.3"), info);
        var iv = RandomNumberGenerator.GetBytes(16);
        var payload = "sealed"u8.ToArray();
        using var aes = Aes.Create();
        aes.Key = contentKey;
        var enveloped = new Cms::EnvelopedData(null,
            new Asn1::DerSet(new Cms::RecipientInfo(ori)),
            new Cms::EncryptedContentInfo(Cms::CmsObjectIdentifiers.Data,
                new X509::AlgorithmIdentifier(new Asn1::DerObjectIdentifier("2.16.840.1.101.3.4.1.42"), new Asn1::DerOctetString(iv)),
                new Asn1::DerOctetString(aes.EncryptCbc(payload, iv))),
            (Asn1::Asn1Set?)null);
        _ = random;
        return new Cms::ContentInfo(Cms::CmsObjectIdentifiers.EnvelopedData, enveloped).GetEncoded(Asn1::Asn1Encodable.Der);
    }

    private static byte[] MlKem768PublicKey()
    {
        var generator = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Generators.MLKemKeyPairGenerator();
        generator.Init(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemKeyGenerationParameters(
            new BouncyCastleCryptography::Org.BouncyCastle.Security.SecureRandom(),
            BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemParameters.ml_kem_768));
        return ((BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPublicKeyParameters)generator
            .GenerateKeyPair().Public).GetEncoded();
    }

    // A minimal DER certificate whose SubjectPublicKeyInfo carries the given algorithm and raw key (the shape
    // MlKemCertificateTests builds): the TBS completed first, signed, then assembled — an AsnWriter cannot encode a
    // half-written sequence. A serial may be pinned, so a spelling-sensitive comparison has a deterministic case.
    private static X509Certificate2 Certificate(string algorithm, byte[] rawKey, int? serial = null)
    {
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = Name();

        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                tbs.WriteInteger(2);   // v3
            }

            tbs.WriteInteger(serial ?? RandomNumberGenerator.GetInt32(1, int.MaxValue));
            WriteAlgorithm(tbs, "1.2.840.10045.4.3.2");
            tbs.WriteEncodedValue(name);
            using (tbs.PushSequence())
            {
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(-1));
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddYears(1));
            }

            tbs.WriteEncodedValue(name);
            using (tbs.PushSequence())
            {
                WriteAlgorithm(tbs, algorithm);
                tbs.WriteBitString(rawKey);
            }
        }

        var tbsBytes = tbs.Encode();
        var signature = signing.SignData(tbsBytes, HashAlgorithmName.SHA256);

        var certificate = new AsnWriter(AsnEncodingRules.DER);
        using (certificate.PushSequence())
        {
            certificate.WriteEncodedValue(tbsBytes);
            WriteAlgorithm(certificate, "1.2.840.10045.4.3.2");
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
