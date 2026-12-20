extern alias BouncyCastleCryptography;

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient;

namespace Alcifra.UnitTests.Certificates;

// The software composite reader key (#2710, slice 4): generated and stored locally, offered to the family's opener
// through IEnvelopeKeyKem + IEnvelopeKeyP256, and issued by the CA against its raw SubjectPublicKeyInfo. The certificate
// here is DER built around the key's REAL public bytes (the same manner as the CA issues it), so the "is this key's"
// checks are proven against the sizes the draft defines rather than against invented bytes.
public class SoftwareCompositeKeyTests
{
    private static readonly string EcdsaSha256 = "1.2.840.10045.4.3.2";   // ecdsa-with-SHA256

    [Fact]
    public void A_generated_key_saves_loads_and_offers_the_drafts_spki()
    {
        using var generated = SoftwareCompositeKey.Generate();
        var path = Path.Combine(Path.GetTempPath(), $"composite-{Guid.NewGuid():N}.key");
        try
        {
            generated.Save(path);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }

            using var loaded = SoftwareCompositeKey.Load(path);
            Assert.Equal(generated.RawPublicKey, loaded.RawPublicKey);
            Assert.False(loaded.HasCertificate);

            // The SPKI the authority issues against: the composite OID and the raw concatenation, as DER.
            var raw = ParseSpki(loaded.SpkiDer);
            Assert.Equal(1249, raw.Length);                       // ML-KEM-768's 1184 + the uncompressed P-256 point's 65
            Assert.Equal(0x04, raw[1184]);                        // the point is UNCOMPRESSED (draft -24)
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_loaded_key_opens_an_envelope_the_family_writer_sealed_to_its_certificate()
    {
        using var key = SoftwareCompositeKey.Generate();
        using var certificate = Certificate(SoftwareCompositeKey.AlgorithmOid, key.RawPublicKey);

        var path = Path.Combine(Path.GetTempPath(), $"composite-{Guid.NewGuid():N}.key");
        try
        {
            // The authority issues; the issued PEM is stored back into the key file.
            key.AttachCertificate(certificate.ExportCertificatePem());
            key.Save(path);
            using var loaded = SoftwareCompositeKey.Load(path);
            Assert.True(loaded.HasCertificate);

            var contentKey = RandomNumberGenerator.GetBytes(32);
            var envelope = Alcifra.Messenger.Client.ConversationKeys.SealTo(contentKey, [certificate]);
            var opened = Alcifra.Keys.Envelopes.EnvelopeOpener.Open(envelope, loaded);
            Assert.Equal(contentKey, opened.Content);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_self_issued_certificate_names_the_holder_and_opens_with_its_key()
    {
        using var key = SoftwareCompositeKey.Generate();
        var pem = key.SelfIssue("petra@manual.alcifra.dev");

        Assert.True(key.HasCertificate);
        using var certificate = X509Certificate2.CreateFromPem(pem);
        Assert.Equal("petra@manual.alcifra.dev", certificate.GetNameInfo(X509NameType.EmailName, forIssuer: false));
        Assert.Equal("petra@manual.alcifra.dev", certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false));

        var contentKey = RandomNumberGenerator.GetBytes(32);
        var envelope = Alcifra.Messenger.Client.ConversationKeys.SealTo(contentKey, [certificate]);
        var opened = Alcifra.Keys.Envelopes.EnvelopeOpener.Open(envelope, key);
        Assert.Equal(contentKey, opened.Content);
    }

    [Fact]
    public void A_certificate_for_another_key_is_refused()
    {
        using var key = SoftwareCompositeKey.Generate();
        using var other = SoftwareCompositeKey.Generate();
        using var wrong = Certificate(SoftwareCompositeKey.AlgorithmOid, other.RawPublicKey);

        Assert.Throws<ArgumentException>(() => key.AttachCertificate(wrong.ExportCertificatePem()));
    }

    private static byte[] ParseSpki(byte[] spkiDer)
    {
        var reader = new AsnReader(spkiDer, AsnEncodingRules.DER).ReadSequence();
        var algorithm = reader.ReadSequence();
        Assert.Equal(SoftwareCompositeKey.AlgorithmOid, algorithm.ReadObjectIdentifier());
        return reader.ReadBitString(out _);
    }

    // A minimal DER certificate whose SubjectPublicKeyInfo carries the composite OID and the raw key bytes — signed for
    // real (ecdsa-with-SHA256) so the loader accepts it; nothing else here is asserted about the certificate.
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
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, "software composite test");
            }
        }

        return writer.Encode();
    }
}
