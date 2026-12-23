using System.Formats.Asn1;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Alcifra.ModuleAbi;

namespace Alcifra.EndToEndTests;

// The UNATTESTED rung, end to end (#2738 decision 2026-12-11, ADR 1158): one switch for every certificate that proves
// nothing — an un-attestable token and the post-quantum software certificate a desktop imports alike — read by the
// enrolment door and the reader answer, and advertised to clients so they offer only what the server would accept.
// The enrolment mechanics live in CertificateEnrolmentTests.cs; this partial is the rung's own subject.
public partial class CertificateEnrolmentTests
{
    // #2738 decision 2026-12-11, ADR 1158: the unattested rung is ONE class — any certificate with no evidence, an
    // un-attestable token and the post-quantum software certificate a desktop imports alike. The enrolment door and the
    // reader answer key off the same switch, and the listing tells a client what the tenant admits.
    [Fact]
    public async Task A_post_quantum_software_certificate_is_admitted_only_by_the_unattested_switch()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var root = Links(await TestJson.Get(rig.Admin, "/api"));
            var pem = CompositeSelfSigned("pq", rig.AdminEmail);

            static bool Flag(JsonElement listing, string name) =>
                listing.GetProperty("items").EnumerateArray()
                    .Single(i => i.GetProperty("moduleId").GetString() == "core")
                    .GetProperty(name).GetBoolean();

            // Nothing admits it yet: no evidence, and the tenant has not allowed the unattested rung.
            await SetCertificateSettingsAsync(rig, selfService: true, parent: rig.RepoId, unattested: false);
            using (var refused = await rig.Admin.PostAsJsonAsync(root["certificates"], new { certificatePem = pem, label = "PQ key" }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("CERTIFICATE_NOT_ATTESTED", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            var before = await TestJson.Get(rig.Admin, "/api/me/self-enrolments");
            Assert.False(Flag(before, "unattestedAllowed"));
            Assert.False(Flag(before, "softwareKeysAllowed"));

            // The ONE unattested switch admits it — the same switch an un-attestable token uses.
            await SetCertificateSettingsAsync(rig, selfService: true, parent: rig.RepoId, unattested: true);
            var after = await TestJson.Get(rig.Admin, "/api/me/self-enrolments");
            Assert.True(Flag(after, "unattestedAllowed"));
            Assert.False(Flag(after, "softwareKeysAllowed"));   // the attested rung's own answer, never implied
            Guid documentId;
            using (var enrolled = await rig.Admin.PostAsJsonAsync(root["certificates"], new { certificatePem = pem, label = "PQ key" }))
            {
                Assert.True(enrolled.IsSuccessStatusCode, await enrolled.Content.ReadAsStringAsync());
                var listed = await enrolled.Content.ReadFromJsonAsync<JsonElement>();
                documentId = listed.GetProperty("documentId").GetGuid();
                Assert.True(listed.GetProperty("usable").GetBoolean());
                Assert.Equal("notAttested", listed.GetProperty("attestation").GetString());
            }

            // Switched off again: still enrolled, no longer addressed — the rule is read at every answer.
            await SetCertificateSettingsAsync(rig, selfService: true, parent: rig.RepoId, unattested: false);
            var row = Assert.Single((await TestJson.Get(rig.Admin, root["certificates"])).EnumerateArray().ToList());
            Assert.Equal(documentId, row.GetProperty("documentId").GetGuid());
            Assert.False(row.GetProperty("usable").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
            Environment.SetEnvironmentVariable(LicensesVariable, null);
        }
    }

    // A certificate whose SubjectPublicKeyInfo carries a COMPOSITE ML-KEM-768 + P-256 key (algorithm 1.3.6.1.5.5.7.6.59,
    // 1184 + 65 octets) — the shape `alcifra certificates kem-keygen` issues under, built as DER because no platform key
    // type names it. Signed with a throwaway P-256 key: enrolment never verifies the certificate's own signature.
    private static string CompositeSelfSigned(string subject, string email)
    {
        const string EcdsaWithSha256 = "1.2.840.10045.4.3.2";
        const string Composite = "1.3.6.1.5.5.7.6.59";
        const string CommonName = "2.5.4.3";
        const string BasicConstraints = "2.5.29.19";
        const string KeyUsage = "2.5.29.15";
        const string SubjectAlternativeName = "2.5.29.17";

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

        void WriteExtension(AsnWriter writer, string oid, bool critical, Action<AsnWriter> value)
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(oid);
                if (critical)
                {
                    writer.WriteBoolean(true);
                }

                using (writer.PushOctetString())
                {
                    value(writer);
                }
            }
        }

        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                tbs.WriteInteger(2);   // v3
            }

            // A random X.509 serial number must not begin with 0x00 (with the next high bit 0) or 0xFF (with the
            // next high bit 1): DER rejects an INTEGER whose first nine bits are all the same, and AsnWriter
            // enforces that on the unsigned form too — a flake at about 1 in 256 runs (#2890 E2E leg 3).
            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] = (byte)((serial[0] % 254) + 1);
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

            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 3, isConstructed: true)))
            using (tbs.PushSequence())
            {
                WriteExtension(tbs, BasicConstraints, critical: true, inner =>
                {
                    using (inner.PushSequence())
                    {
                    }
                });
                // KeyAgreement alone: a reader key, never DigitalSignature (ADR 1250). 0x08 with 3 unused bits sets bit 4.
                WriteExtension(tbs, KeyUsage, critical: true, inner => inner.WriteBitString([0x08], unusedBitCount: 3));
                WriteExtension(tbs, SubjectAlternativeName, critical: false, inner =>
                {
                    using (inner.PushSequence())
                    {
                        // rfc822Name is GeneralName [1] IMPLICIT IA5String: the tag replaces the string's own.
                        inner.WriteCharacterString(UniversalTagNumber.IA5String, email, new Asn1Tag(TagClass.ContextSpecific, 1));
                    }
                });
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
