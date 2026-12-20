using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.Keys.Envelopes;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace Alcifra.ApiClient;

/// <summary>
/// The user's own post-quantum reader key (#2710, slice 4): a composite ML-KEM-768 + P-256 keypair generated and held in
/// software — the KEM half has no hardware yet, and the classical half may move to a card or secure element later without
/// the certificate shape changing. One key, presented to the family's opener through
/// <see cref="IEnvelopeKeyKem"/> and <see cref="IEnvelopeKeyP256"/>, so it opens both the sealed content the server
/// addresses to it and the core's possession-binding challenge.
/// </summary>
/// <remarks>
/// <para>
/// <b>The certificate comes from the CA</b> (OID <c>1.3.6.1.5.5.7.6.59</c>, issuance against a possession challenge):
/// before it exists, the key answers the challenge with its two halves and offers <see cref="SpkiDer"/>; after the
/// administrator-mediated enrolment, the issued PEM is stored back into the key file.
/// </para>
/// <para>
/// <b>The stored form is a typed JSON document</b> (ADR 1114), written with owner-only permissions; its protection at
/// rest is the file system's, and moving the halves into the operating system's credential store is recorded debt —
/// a software reader key deserves the platform's custody the day the desktop stores them, which is why the save takes
/// the path it is told rather than choosing one.
/// </para>
/// </remarks>
public sealed class SoftwareCompositeKey : IEnvelopeKeyKem, IEnvelopeKeyP256, IEnvelopeOpener, IDisposable
{
    /// <summary>The composite algorithm the key is issued under (draft-ietf-lamps-pq-composite-kem-24).</summary>
    public const string AlgorithmOid = "1.3.6.1.5.5.7.6.59";

    /// <summary>The stored format's discriminator, so a foreign JSON file is refused rather than half-read.</summary>
    public const string Format = "alcifra-software-composite-key";

    private const int MlKem768PublicKeyLength = 1184;
    private const int P256PointLength = 65;

    private readonly byte[] _mlKemPublic;
    private readonly byte[] _p256Public;
    private readonly byte[] _mlKemPrivate;
    private readonly byte[] _p256Private;
    private X509Certificate2? _certificate;

    private SoftwareCompositeKey(byte[] mlKemPublic, byte[] p256Public, byte[] mlKemPrivate, byte[] p256Private, X509Certificate2? certificate) =>
        (_mlKemPublic, _p256Public, _mlKemPrivate, _p256Private, _certificate) = (mlKemPublic, p256Public, mlKemPrivate, p256Private, certificate);

    /// <summary>The issued certificate (absent until the authority has signed the key).</summary>
    /// <exception cref="InvalidOperationException">The key has not been issued a certificate yet.</exception>
    public X509Certificate2 Certificate =>
        _certificate ?? throw new InvalidOperationException("This composite key has no certificate yet; it must be issued by the authority first.");

    /// <summary>Whether the authority's certificate for this key is known.</summary>
    public bool HasCertificate => _certificate is not null;

    /// <summary>The certificate PEM to hand back to the stored form when it is saved.</summary>
    public string? CertificatePem => _certificate?.ExportCertificatePem();

    /// <summary>Generates a fresh keypair: ML-KEM-768 and P-256, both in software (BouncyCastle's managed KEM).</summary>
    public static SoftwareCompositeKey Generate()
    {
        var random = new SecureRandom();
        var kemGenerator = new MLKemKeyPairGenerator();
        kemGenerator.Init(new MLKemKeyGenerationParameters(random, MLKemParameters.ml_kem_768));
        var kem = kemGenerator.GenerateKeyPair();
        var mlKemPrivate = (MLKemPrivateKeyParameters)kem.Private;

        var curve = SecNamedCurves.GetByName("secp256r1");
        var ecGenerator = new ECKeyPairGenerator();
        ecGenerator.Init(new ECKeyGenerationParameters(new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H), random));
        var ec = ecGenerator.GenerateKeyPair();

        return new SoftwareCompositeKey(
            ((MLKemPublicKeyParameters)kem.Public).GetEncoded(),
            ((ECPublicKeyParameters)ec.Public).Q.GetEncoded(false),
            mlKemPrivate.GetEncoded(),
            Pad32(((ECPrivateKeyParameters)ec.Private).D.ToByteArrayUnsigned()),
            certificate: null);
    }

    /// <summary>
    /// The SubjectPublicKeyInfo the authority issues against: the ML-KEM-768 encapsulation key followed by the
    /// UNCOMPRESSED P-256 point — the draft's raw concatenation, 1249 octets, built as DER rather than concatenated text.
    /// </summary>
    public byte[] SpkiDer => new SubjectPublicKeyInfo(
        new AlgorithmIdentifier(new DerObjectIdentifier(AlgorithmOid)),
        new DerBitString(RawPublicKey)).GetEncoded(Asn1Encodable.Der);

    /// <summary>The raw subject public key bits: <c>ML-KEM-768 encapsulation key || uncompressed P-256 point</c>.</summary>
    public byte[] RawPublicKey => [.. _mlKemPublic, .. _p256Public];

    /// <summary>The issued certificate, attached after the authority signed the key; refused unless it carries THIS key.</summary>
    public void AttachCertificate(string certificatePem)
    {
        var certificate = X509Certificate2.CreateFromPem(certificatePem);
        if (!string.Equals(certificate.PublicKey.Oid.Value, AlgorithmOid, StringComparison.Ordinal))
        {
            var actual = certificate.PublicKey.Oid.Value;
            certificate.Dispose();
            throw new ArgumentException($"The certificate's key is {actual}, not {AlgorithmOid}: it is not this key's.", nameof(certificatePem));
        }

        if (!certificate.PublicKey.EncodedKeyValue.RawData.AsSpan().SequenceEqual(RawPublicKey))
        {
            certificate.Dispose();
            throw new ArgumentException("The certificate carries a different public key; it is not this key's.", nameof(certificatePem));
        }

        _certificate?.Dispose();
        _certificate = certificate;
    }

    /// <summary>
    /// Attaches a self-issued certificate naming <paramref name="holder"/> as CN and e-mail address (for a demo or
    /// capture key the tenant admits without attestation; the CA is the production issuer). The certificate's SPKI is
    /// this key's composite point, signed by a throwaway P-256 key — as the mobile app's software key files one — and
    /// the core's possession-binding door still proves possession by opening its CMS challenge with this key.
    /// </summary>
    public string SelfIssue(string holder)
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = SelfIssuedName(holder);

        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                tbs.WriteInteger(2);
            }

            tbs.WriteInteger(RandomNumberGenerator.GetInt32(1, int.MaxValue));
            WriteEcdsaAlgorithm(tbs);
            tbs.WriteEncodedValue(name);
            using (tbs.PushSequence())
            {
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddMinutes(-5));
                tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddYears(1));
            }

            tbs.WriteEncodedValue(name);
            using (tbs.PushSequence())
            {
                using (tbs.PushSequence())
                {
                    tbs.WriteObjectIdentifier(AlgorithmOid);
                }

                tbs.WriteBitString(RawPublicKey);
            }
        }

        var tbsBytes = tbs.Encode();
        var signature = signingKey.SignData(tbsBytes, HashAlgorithmName.SHA256);
        var certificate = new AsnWriter(AsnEncodingRules.DER);
        using (certificate.PushSequence())
        {
            certificate.WriteEncodedValue(tbsBytes);
            WriteEcdsaAlgorithm(certificate);
            certificate.WriteBitString(signature);
        }

        using var loaded = X509CertificateLoader.LoadCertificate(certificate.Encode());
        var pem = loaded.ExportCertificatePem();
        AttachCertificate(pem);
        return pem;
    }

    private static void WriteEcdsaAlgorithm(AsnWriter writer)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("1.2.840.10045.4.3.2");
        }
    }

    private static byte[] SelfIssuedName(string holder)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSetOf())
            {
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.5.4.3");
                    writer.WriteCharacterString(UniversalTagNumber.UTF8String, holder);
                }

                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("1.2.840.113549.1.9.1");
                    writer.WriteCharacterString(UniversalTagNumber.IA5String, holder);
                }
            }
        }

        return writer.Encode();
    }

    /// <summary>Writes the key to <paramref name="path"/> as a typed JSON document with owner-only permissions.</summary>
    public void Save(string path)
    {
        File.WriteAllText(path, ToJson());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>The key as the stored document, for a host that wraps it before writing (OS-credential custody).</summary>
    public string ToJson() => JsonSerializer.Serialize(
        new Stored(Format, 1,
            Convert.ToBase64String(_mlKemPublic), Convert.ToBase64String(_p256Public),
            Convert.ToBase64String(_mlKemPrivate), Convert.ToBase64String(_p256Private), CertificatePem),
        JsonOptions);

    /// <summary>Reads a key written by <see cref="Save"/>, refusing a foreign or malformed document by name.</summary>
    /// <exception cref="InvalidDataException">The file is not a software composite key.</exception>
    public static SoftwareCompositeKey Load(string path) => FromJson(File.ReadAllText(path), path);

    /// <summary>Reads the stored document a host unwrapped itself (OS-credential custody), refusing it by name.</summary>
    public static SoftwareCompositeKey FromJson(string json, string path)
    {
        Stored? stored;
        try
        {
            stored = JsonSerializer.Deserialize<Stored>(json, JsonOptions);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} is not a software composite key.", e);
        }

        if (stored is not { Format: Format }
            || stored.MlKemPublic is not { Length: > 0 } || stored.P256Public is not { Length: > 0 }
            || stored.MlKemPrivate is not { Length: > 0 } || stored.P256Private is not { Length: > 0 })
        {
            throw new InvalidDataException($"{path} is not a software composite key.");
        }

        var key = new SoftwareCompositeKey(
            Convert.FromBase64String(stored.MlKemPublic), Convert.FromBase64String(stored.P256Public),
            Convert.FromBase64String(stored.MlKemPrivate), Convert.FromBase64String(stored.P256Private), certificate: null);
        if (stored.CertificatePem is { Length: > 0 } pem)
        {
            key.AttachCertificate(pem);
        }

        return key;
    }

    // ---- The two halves an opener asks for ----------------------------------

    /// <inheritdoc />
    public void Unlock()
    {
        // Software key: no PIN, no hardware.
    }

    /// <inheritdoc />
    public byte[] Decapsulate(byte[] ciphertext)
    {
        var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
        decapsulator.Init(MLKemPrivateKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, _mlKemPrivate));
        var secret = new byte[decapsulator.SecretLength];
        decapsulator.Decapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);
        return secret;
    }

    /// <inheritdoc />
    public byte[] AgreeP256(byte[] ephemeralPoint)
    {
        var curve = SecNamedCurves.GetByName("secp256r1");
        var domain = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H);
        var agreement = new ECDHBasicAgreement();
        agreement.Init(new ECPrivateKeyParameters(new BigInteger(1, _p256Private), domain));
        return Pad32(agreement.CalculateAgreement(new ECPublicKeyParameters(curve.Curve.DecodePoint(ephemeralPoint), domain))
            .ToByteArrayUnsigned());
    }

    /// <inheritdoc />
    public byte[] AgreeX25519(byte[] ephemeralPublicKey) =>
        throw new NotSupportedException("This composite key's second half is P-256, not X25519.");

    /// <inheritdoc />
    public byte[] Agree(byte[] originatorPoint) =>
        throw new NotSupportedException("A composite KEM key takes no ECDH recipient.");

    /// <inheritdoc />
    public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) =>
        throw new NotSupportedException("A composite KEM key takes no key transport.");

    // ---- IEnvelopeOpener: the same key, as the client funnels ask for it ----

    /// <inheritdoc />
    public Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType) =>
        Task.FromResult((Alcifra.Keys.Envelopes.EnvelopeOpener.Open(SmimeEnvelope.Cms(envelope), this).Content, "application/octet-stream"));

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_mlKemPrivate);
        CryptographicOperations.ZeroMemory(_p256Private);
        _certificate?.Dispose();
    }

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length >= 32)
        {
            return value;
        }

        var padded = new byte[32];
        value.CopyTo(padded, 32 - value.Length);
        return padded;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The stored document; a typed model, never concatenated fragments (ADR 1114).</summary>
    private sealed record Stored(
        string Format, int Version, string MlKemPublic, string P256Public, string MlKemPrivate, string P256Private, string? CertificatePem);
}
