using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;

namespace Alcifra.TestSupport;

/// <summary>
/// A throwaway certificate whose SubjectPublicKeyInfo carries a composite ML-KEM-768 + P-256 key (algorithm
/// 1.3.6.1.5.5.7.6.59, 1184 + 65 octets) — the shape the post-quantum software key issues under (#2710, ADR 1139).
/// Built as DER because no platform key type names it; signed with a throwaway P-256 key, as enrolment never
/// verifies the certificate's own signature.
/// </summary>
public static class TestCompositeCertificate
{
    public static string Pem(string subject)
    {
        const string EcdsaWithSha256 = "1.2.840.10045.4.3.2";
        const string Composite = "1.3.6.1.5.5.7.6.59";
        const string CommonName = "2.5.4.3";

        var compositeKey = new byte[1184 + 65];
        RandomNumberGenerator.Fill(compositeKey.AsSpan(0, 1184));
        compositeKey[1184] = 0x04;   // an uncompressed P-256 point
        RandomNumberGenerator.Fill(compositeKey.AsSpan(1185));

        void WriteAlgorithm(AsnWriter writer)
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(EcdsaWithSha256);
            }
        }

        void WriteName(AsnWriter writer)
        {
            using (writer.PushSequence())
            using (writer.PushSetOf())
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(CommonName);
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, subject);
            }
        }

        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                tbs.WriteInteger(2);   // v3
            }

            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] = (byte)((serial[0] % 254) + 1);   // DER INTEGER: no leading 0x00 with a high bit of 0
            tbs.WriteIntegerUnsigned(serial);
            WriteAlgorithm(tbs);
            WriteName(tbs);
            using (tbs.PushSequence())
            {
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(-1));
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(30));
            }

            WriteName(tbs);
            using (tbs.PushSequence())
            {
                using (tbs.PushSequence())
                {
                    tbs.WriteObjectIdentifier(Composite);
                }

                tbs.WriteBitString(compositeKey);
            }
        }

        var tbsDer = tbs.Encode();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signature = signer.SignData(tbsDer, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var der = new AsnWriter(AsnEncodingRules.DER);
        using (der.PushSequence())
        {
            der.WriteEncodedValue(tbsDer);
            WriteAlgorithm(der);
            der.WriteBitString(signature);
        }

        return PemEncoding.WriteString("CERTIFICATE", der.Encode());
    }
}
