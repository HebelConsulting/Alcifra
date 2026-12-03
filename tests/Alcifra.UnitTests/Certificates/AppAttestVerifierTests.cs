using System.Formats.Asn1;
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;

namespace Alcifra.UnitTests.Certificates;

/// <summary>
/// The App Attest gate's refusals (#385, ADR 1129). The positive path needs a device-produced attestation (the walk
/// captures one as the fixture); what can be held here is that every malformed or foreign object is refused with its
/// reason — never admitted by accident.
/// </summary>
public class AppAttestVerifierTests
{
    private static readonly byte[] Nonce = new byte[32];

    [Fact]
    public void An_installation_that_accepts_no_app_id_accepts_no_attestation()
    {
        var verdict = AppAttestVerifier.Verify(new byte[] { 0xa0 }, Nonce, []);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains("AppAttest:AllowedAppIds", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Garbage_is_refused_as_malformed()
    {
        var verdict = AppAttestVerifier.Verify([0xde, 0xad, 0xbe, 0xef], Nonce, ["T.com.alcifra.mobile"]);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
    }

    [Fact]
    public void An_object_whose_format_is_not_app_attest_is_refused()
    {
        var writer = new CborWriter();
        writer.WriteStartMap(3);
        writer.WriteTextString("fmt");
        writer.WriteTextString("packed");   // WebAuthn, not App Attest
        writer.WriteTextString("attStmt");
        writer.WriteStartMap(0);
        writer.WriteEndMap();
        writer.WriteTextString("authData");
        writer.WriteByteString([]);
        writer.WriteEndMap();

        var verdict = AppAttestVerifier.Verify(writer.Encode(), Nonce, ["T.com.alcifra.mobile"]);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains("apple-appattest", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_authData_too_short_to_carry_its_fields_is_refused()
    {
        var writer = new CborWriter();
        writer.WriteStartMap(3);
        writer.WriteTextString("fmt");
        writer.WriteTextString("apple-appattest");
        writer.WriteTextString("attStmt");
        writer.WriteStartMap(1);
        writer.WriteTextString("x5c");
        writer.WriteStartArray(1);
        writer.WriteByteString([]);   // an empty certificate entry: the read refuses before any chain work
        writer.WriteEndArray();
        writer.WriteEndMap();
        writer.WriteTextString("authData");
        writer.WriteByteString([1, 2, 3]);
        writer.WriteEndMap();

        var verdict = AppAttestVerifier.Verify(writer.Encode(), Nonce, ["T.com.alcifra.mobile"]);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
    }

    // The AAGUID names the ENVIRONMENT (ADR 1129): "appattestdevelop" for a development-provisioned build — what a walk
    // installs — and "appattest" zero-padded for production. Both must pass the marker check; measured on the device,
    // 2026-12-03, when only the production marker was accepted and a perfectly good development attestation was refused.
    [Theory]
    [InlineData("appattestdevelop")]
    [InlineData("appattest")]
    public void Both_of_App_Attest_s_environment_markers_pass_the_marker_check(string marker)
    {
        const string appId = "T.com.alcifra.mobile";
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var coseKey = CoseKey(signing.ExportParameters(false));
        var authData = AuthData(marker, coseKey, appId);

        var verdict = AppAttestVerifier.Verify(Frame(ThrowawayCertificate(), authData), Nonce, [appId]);

        // The marker passed, the app id matched and the credential id was the key's own hash: the flow stops at the
        // duplicate certificate, which by construction holds a DIFFERENT key.
        Assert.Equal(AttestationOutcome.KeyMismatch, verdict.Outcome);
        Assert.DoesNotContain("AAGUID", verdict.Reason, StringComparison.Ordinal);
    }

    // The credential id is SHA-256 of "the public key" in whichever encoding Apple's material used that day: the
    // COSE_Key bytes, the X.509 SPKI, or the X9.63 uncompressed point (Apple's validating-server sample hashes
    // SecKeyCopyExternalRepresentation). A real device answered the point encoding, measured 2026-12-03.
    [Theory]
    [InlineData(CredentialIdEncoding.Cose)]
    [InlineData(CredentialIdEncoding.Spki)]
    [InlineData(CredentialIdEncoding.Point)]
    public void Every_encoding_of_the_key_is_accepted_for_the_credential_id(CredentialIdEncoding encoding)
    {
        const string appId = "T.com.alcifra.mobile";
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var coseKey = CoseKey(signing.ExportParameters(false));
        var authData = AuthData(marker: "appattestdevelop", coseKey, appId, encoding);

        var verdict = AppAttestVerifier.Verify(Frame(ThrowawayCertificate(), authData), Nonce, [appId]);

        Assert.Equal(AttestationOutcome.KeyMismatch, verdict.Outcome);
        Assert.DoesNotContain("credential id", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_credential_id_that_is_no_encoding_of_its_key_is_refused()
    {
        const string appId = "T.com.alcifra.mobile";
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var coseKey = CoseKey(signing.ExportParameters(false));
        var authData = AuthData(marker: "appattestdevelop", coseKey, appId);
        authData[55] ^= 0xFF;   // the credential id's first byte no longer hashes to the key

        var verdict = AppAttestVerifier.Verify(Frame(ThrowawayCertificate(), authData), Nonce, [appId]);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains("credential id", verdict.Reason, StringComparison.Ordinal);
    }

    // The nonce extension is DER `SEQUENCE { nonce [1] EXPLICIT OCTET STRING }` — CONTEXT TAG 1. A [0] reader refused
    // every genuine attestation as a nonce mismatch (measured 2026-12-03); this builds the extension so the tag is
    // pinned by construction, not only by a committed device fixture.
    [Fact]
    public void The_nonce_extension_is_read_at_context_tag_1()
    {
        const string appId = "T.com.alcifra.mobile";
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var coseKey = CoseKey(signer.ExportParameters(false));
        var authData = AuthData("appattestdevelop", coseKey, appId);

        var expected = SHA256.HashData([.. authData, .. SHA256.HashData(Nonce)]);
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
        {
            writer.WriteOctetString(expected);
        }

        var request = new CertificateRequest("CN=app-attest-test", signer, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509Extension("1.2.840.113635.100.8.2", writer.Encode(), critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var verdict = AppAttestVerifier.Verify(Frame(certificate, authData), Nonce, [appId]);

        // The nonce held (and the key matched, and the certificate is in its window), so the flow reached the chain:
        // a throwaway certificate cannot walk to Apple's root, and nothing says "nonce" any more.
        Assert.DoesNotContain("nonce", verdict.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(AttestationOutcome.Verified, verdict.Outcome);
    }

    [Fact]
    public void An_unknown_AAGUID_is_refused()
    {
        var authData = AuthData(marker: null, coseKey: [], appId: "T.com.alcifra.mobile");

        var verdict = AppAttestVerifier.Verify(Frame(ThrowawayCertificate(), authData), Nonce, ["T.com.alcifra.mobile"]);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains("AAGUID", verdict.Reason, StringComparison.Ordinal);
    }

    // authData as Apple lays it out: rpIdHash, a flag byte, the counter, the 16-byte AAGUID, the credential id (length
    // then bytes: SHA-256 of the attested key — Apple's own material hashes it as the COSE_Key bytes, the X.509 SPKI,
    // or the X9.63 uncompressed point), then the attested key.
    private static byte[] AuthData(string? marker, byte[] coseKey, string appId, CredentialIdEncoding encoding = CredentialIdEncoding.Cose)
    {
        var aaguid = new byte[16];
        System.Text.Encoding.ASCII.GetBytes(marker ?? "appattestx").CopyTo(aaguid);
        var credentialId = encoding switch
        {
            CredentialIdEncoding.Cose => SHA256.HashData(coseKey),
            CredentialIdEncoding.Spki => SHA256.HashData(SubjectPublicKeyInfoOf(coseKey)),
            _ => SHA256.HashData(X963PointOf(coseKey)),
        };

        using var stream = new MemoryStream();
        stream.Write(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(appId)));
        stream.WriteByte(0x40);                              // attested data included
        stream.Write([0, 0, 0, 1]);                          // counter
        stream.Write(aaguid);
        stream.Write([(byte)(credentialId.Length >> 8), (byte)credentialId.Length]);
        stream.Write(credentialId);
        stream.Write(coseKey);
        return stream.ToArray();
    }

    public enum CredentialIdEncoding
    {
        Cose,
        Spki,
        Point,
    }

    // The X and Y of the key inside a COSE_Key, as the verifier reads them.
    private static (byte[] X, byte[] Y) CoordinatesOf(byte[] coseKey)
    {
        var reader = new CborReader(coseKey, CborConformanceMode.Lax);
        var count = reader.ReadStartMap();
        byte[]? x = null, y = null;
        for (var i = 0; i < count; i++)
        {
            switch (reader.ReadInt32())
            {
                case -2:
                    x = reader.ReadByteString();
                    break;
                case -3:
                    y = reader.ReadByteString();
                    break;
                default:
                    reader.SkipValue();
                    break;
            }
        }

        return (x!, y!);
    }

    // The X9.63 uncompressed point (04‖X‖Y) — SecKeyCopyExternalRepresentation's shape.
    private static byte[] X963PointOf(byte[] coseKey)
    {
        var (x, y) = CoordinatesOf(coseKey);
        return [0x04, .. x, .. y];
    }

    // The X.509 SubjectPublicKeyInfo, built by the platform rather than by hand, so the test and the verifier's own
    // DER writer must agree byte for byte.
    private static byte[] SubjectPublicKeyInfoOf(byte[] coseKey)
    {
        var (x, y) = CoordinatesOf(coseKey);
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = x, Y = y },
        });
        return key.ExportSubjectPublicKeyInfo();
    }

    // The attested P-256 key as Apple carries it: a COSE_Key (EC2, ES256, crv 1).
    private static byte[] CoseKey(ECParameters parameters)
    {
        var writer = new CborWriter();
        writer.WriteStartMap(5);
        writer.WriteInt32(1);
        writer.WriteInt32(2);    // kty: EC2
        writer.WriteInt32(3);
        writer.WriteInt32(-7);   // alg: ES256
        writer.WriteInt32(-1);
        writer.WriteInt32(1);    // crv: P-256
        writer.WriteInt32(-2);
        writer.WriteByteString(parameters.Q.X!);
        writer.WriteInt32(-3);
        writer.WriteByteString(parameters.Q.Y!);
        writer.WriteEndMap();
        return writer.Encode();
    }

    // The CBOR envelope around the authData: fmt apple-appattest, attStmt { x5c: [cert] }, authData.
    private static byte[] Frame(X509Certificate2 certificate, byte[] authData)
    {
        var writer = new CborWriter();
        writer.WriteStartMap(3);
        writer.WriteTextString("fmt");
        writer.WriteTextString("apple-appattest");
        writer.WriteTextString("attStmt");
        writer.WriteStartMap(1);
        writer.WriteTextString("x5c");
        writer.WriteStartArray(1);
        writer.WriteByteString(certificate.RawData);
        writer.WriteEndArray();
        writer.WriteEndMap();
        writer.WriteTextString("authData");
        writer.WriteByteString(authData);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static X509Certificate2 ThrowawayCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=app-attest-test", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
