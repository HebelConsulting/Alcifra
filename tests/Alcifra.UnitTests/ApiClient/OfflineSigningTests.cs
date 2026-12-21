using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Offline write-back signing (ADR 1230): the typed header is signed once per batch with the device key, verifies with
// the certificate's public key, and any change to header or entries breaks it. A retry of the same signed batch keeps
// its signature (one prompt, reused).
public sealed class OfflineSigningTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Theory]
    [InlineData(OfflineSignatureAlgorithm.EcdsaSha256)]
    [InlineData(OfflineSignatureAlgorithm.EcdsaSha384)]
    [InlineData(OfflineSignatureAlgorithm.RsaSha256)]
    public async Task A_batch_is_signed_once_with_the_typed_header_and_verifies_against_its_entries(OfflineSignatureAlgorithm expected)
    {
        using var certificate = Certificate(expected);
        var key = new SoftwareSigningKey(certificate);
        var entries = TwoEntries();
        var signer = new OfflineBatchSigner(key);

        var batch = await signer.SignAsync(Guid.NewGuid(), entries, batchId: Guid.NewGuid(), nonce: new byte[32]);

        Assert.Equal(expected, batch.Algorithm);
        Assert.Equal(1, key.SignCalls);
        Assert.Equal(entries.Select(e => e.Sequence).Order(), batch.Entries.Select(e => e.Sequence));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(certificate.RawData)), batch.Header.CertificateThumbprint);
        Assert.Equal(key.DeviceId, batch.Header.DeviceId);
        Assert.Equal(OfflineSyncBatches.EntriesHash(entries), batch.Header.EntriesHash);
        Assert.Contains("\"batchId\"", System.Text.Encoding.UTF8.GetString(batch.Header.CanonicalBytes()), StringComparison.Ordinal);
        Assert.True(OfflineSyncBatches.Verify(certificate, batch));

        // Same-batch retry reuses the signature and asks for no new presence.
        Assert.True(OfflineSyncBatches.Verify(certificate, batch));
        Assert.Equal(1, key.SignCalls);

        // Changing anything the signature covers breaks verification.
        Assert.False(OfflineSyncBatches.Verify(certificate, batch with { Header = batch.Header with { Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) } }));
        Assert.False(OfflineSyncBatches.Verify(certificate, batch with { Header = batch.Header with { LastSequence = batch.Header.LastSequence + 1 } }));
        Assert.False(OfflineSyncBatches.Verify(certificate, batch with { Header = batch.Header with { DeviceId = Guid.NewGuid() } }));
        Assert.False(OfflineSyncBatches.Verify(certificate, batch with { Entries = [entries[0]] }));
        var alteredSignature = Convert.FromBase64String(batch.Signature);
        alteredSignature[^1] ^= 0x01;
        Assert.False(OfflineSyncBatches.Verify(certificate, batch with { Signature = Convert.ToBase64String(alteredSignature) }));

        // A changed selection needs a new signature, which is a new prompt.
        var second = await signer.SignAsync(batch.Header.JournalId, [entries[0]]);
        Assert.Equal(2, key.SignCalls);
        Assert.NotEqual(batch.Header, second.Header);
        Assert.True(OfflineSyncBatches.Verify(certificate, second));
    }

    [Fact]
    public void Unsupported_keys_and_mismatched_algorithms_are_refused()
    {
        using var rsa = RsaWithUsage(X509KeyUsageFlags.DigitalSignature, 2048);
        using var weakRsa = RsaWithUsage(X509KeyUsageFlags.DigitalSignature, 1024);
        using var p521 = Ecdsa(521, X509KeyUsageFlags.DigitalSignature);
        using var x25519 = Alcifra.TestSupport.TestX25519Certificate.Create();

        Assert.Throws<OfflineSigningException>(() => OfflineSignature.AlgorithmFor(x25519));
        Assert.Throws<OfflineSigningException>(() => OfflineSignature.AlgorithmFor(weakRsa));
        Assert.Throws<OfflineSigningException>(() => OfflineSignature.AlgorithmFor(p521));
        Assert.False(OfflineSignature.Matches(rsa, OfflineSignatureAlgorithm.EcdsaSha256));
        Assert.Throws<OfflineSigningException>(() => OfflineSignature.Sign(rsa, OfflineSignatureAlgorithm.EcdsaSha256, [1, 2, 3]));
        Assert.False(OfflineSignature.Verify(rsa, OfflineSignatureAlgorithm.EcdsaSha256, [1, 2, 3], [4, 5, 6]));
    }

    [Fact]
    public void One_entry_can_be_validated_outside_a_full_chain_and_parsed_from_json()
    {
        var first = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: Guid.NewGuid()), null, new RenamePayload("One"), authoredAt: Now);
        var second = SyncJournal.Next([first], Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: Guid.NewGuid()), null, new RenamePayload("Two"), authoredAt: Now.AddSeconds(1));

        SyncJournal.ValidateEntry(second);
        var json = JsonSerializer.Serialize(second, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"operation\":\"rename\"", json, StringComparison.Ordinal);
        var parsed = SyncJournal.ParseEntry(JsonDocument.Parse(json).RootElement);
        Assert.Equal(second.Hash, parsed.Hash);
        Assert.Equal(second.Sequence, parsed.Sequence);
        Assert.Equal("Two", SyncJournal.PayloadOf<RenamePayload>(parsed).Name);
    }

    [Fact]
    public void Per_item_fingerprints_distinguish_values_presence_and_annotation_style()
    {
        Assert.Equal(OfflineSyncFingerprint.IndexField(["a"]), OfflineSyncFingerprint.IndexField(["a"]));
        Assert.NotEqual(OfflineSyncFingerprint.IndexField(["a"]), OfflineSyncFingerprint.IndexField(["b"]));
        Assert.NotEqual(OfflineSyncFingerprint.Tag(false, "x"), OfflineSyncFingerprint.Tag(true, "x"));
        Assert.NotEqual(OfflineSyncFingerprint.Reference(false, Guid.Empty), OfflineSyncFingerprint.Reference(true, Guid.Empty));
        var plain = new AnnotationPayload(0, 0, 0.2, 0.3, null, null, null, "Note", "#FFEB3B");
        var styled = plain with { TextStyle = new AnnotationTextStylePayload("Inter", 12, 1, Bold: true) };
        Assert.NotEqual(OfflineSyncFingerprint.Annotation(plain), OfflineSyncFingerprint.Annotation(styled));
        Assert.NotEqual(OfflineSyncFingerprint.Absent, OfflineSyncFingerprint.Annotation(plain));
        Assert.Equal("urgent", OfflineSyncFingerprint.NormalizeTag("  Urgent "));
        Assert.Equal(string.Empty, OfflineSyncFingerprint.NormalizeTag(new string('x', 101)));
    }

    private static List<SyncJournalEntry> TwoEntries()
    {
        var document = Guid.NewGuid();
        var first = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: document), new SyncJournalBase("\"etag\""), new RenamePayload("One"), authoredAt: Now);
        var second = SyncJournal.Next([first], Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
            new SyncJournalTarget(DocumentId: document, FieldDefinitionId: Guid.NewGuid()),
            new SyncJournalBase("\"etag\""), new IndexFieldPayload(["a", "b"]), authoredAt: Now.AddSeconds(1));
        return [first, second];
    }

    private static X509Certificate2 Certificate(OfflineSignatureAlgorithm algorithm) => algorithm switch
    {
        OfflineSignatureAlgorithm.EcdsaSha256 => Ecdsa(256, X509KeyUsageFlags.DigitalSignature),
        OfflineSignatureAlgorithm.EcdsaSha384 => Ecdsa(384, X509KeyUsageFlags.DigitalSignature),
        _ => RsaWithUsage(X509KeyUsageFlags.DigitalSignature, 2048),
    };

    private static X509Certificate2 RsaWithUsage(X509KeyUsageFlags usage, int bits)
    {
        using var key = RSA.Create(bits);
        var request = new CertificateRequest("CN=Offline signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        using var made = request.CreateSelfSigned(Now.AddDays(-1), Now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 Ecdsa(int bits, X509KeyUsageFlags usage)
    {
        var curve = bits switch
        {
            384 => ECCurve.NamedCurves.nistP384,
            521 => ECCurve.NamedCurves.nistP521,
            _ => ECCurve.NamedCurves.nistP256,
        };
        using var key = ECDsa.Create(curve);
        var request = new CertificateRequest("CN=Offline signer", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        var serial = new byte[12];
        RandomNumberGenerator.Fill(serial);
        using var made = request.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(key), Now.AddDays(-1), Now.AddYears(1), serial);
        using var withKey = made.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class SoftwareSigningKey(X509Certificate2 certificate) : IOfflineSigningKey
    {
        public X509Certificate2 Certificate { get; } = certificate;
        public Guid DeviceId { get; } = Guid.NewGuid();
        public int SignCalls { get; private set; }

        public Task<byte[]> SignAsync(OfflineSignatureAlgorithm algorithm, byte[] data, CancellationToken cancellationToken = default)
        {
            SignCalls++;
            return Task.FromResult(OfflineSignature.Sign(Certificate, algorithm, data));
        }
    }
}
