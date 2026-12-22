using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MimeKit;
using MimeKit.Cryptography;
using Alcifra.ApiClient;
using Alcifra.DesktopClient.Services;
using Alcifra.Keys.Envelopes;
using Alcifra.ApiClient.Offline;
using EnvelopeOpener = Alcifra.ApiClient.Offline.EnvelopeOpener;

namespace Alcifra.UiEndToEndTests;

// The composite opener arm and its store (#2710, slice 4b): the user's software post-quantum keys open what the server
// seals to them through the SAME funnel as every other key, and the store only hands on keys the authority has issued.
[Collection(UiCollection.Name)]
public class DesktopCompositeEnvelopeTests : IDisposable
{
    private const string Marker = "DESKTOP-OPENED-WITH-THE-COMPOSITE-KEY";

    private readonly Func<X509Certificate2Collection> _originalKeys = EnvelopeOpener.Keys;
    private readonly IReadOnlyList<EnvelopeOpener.Opener> _originalOpeners = EnvelopeOpener.Openers;
    private readonly Func<IReadOnlyList<X509Certificate2>> _originalCards = EnvelopeOpener.CardCertificatesSeen;
    private readonly Func<IReadOnlyList<SoftwareCompositeKey>> _originalComposite = EnvelopeOpener.CompositeKeys;
    private readonly Func<CancellationToken, Task<EnrolledKeysAnswer>> _originalSignedIn = EnvelopeOpener.SignedIn;

    public void Dispose()
    {
        EnvelopeOpener.Keys = _originalKeys;
        EnvelopeOpener.Openers = _originalOpeners;
        EnvelopeOpener.CardCertificatesSeen = _originalCards;
        EnvelopeOpener.CompositeKeys = _originalComposite;
        EnvelopeOpener.SignedIn = _originalSignedIn;
    }

    [Fact]
    public async Task A_document_sealed_to_a_stored_composite_key_opens_through_the_funnel()
    {
        using var key = SoftwareCompositeKey.Generate();
        using var certificate = CompositeCertificate(key);
        key.AttachCertificate(certificate.ExportCertificatePem());

        // Only the composite arm can open here: no platform store keys, no card; the session admits this key (ADR 0969).
        EnvelopeOpener.Keys = () => [];
        EnvelopeOpener.CardCertificatesSeen = () => [];
        EnvelopeOpener.CompositeKeys = () => [key];
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([EnrolledKey.Of(certificate, "Office key")]));

        var payload = SmimeEnvelope.Part(Encoding.ASCII.GetBytes(Marker), "application/pdf");
        var envelope = Wrapped(Alcifra.Messenger.Client.ConversationKeys.SealTo(payload, [certificate]));

        var (bytes, contentType) = await EnvelopeOpener.OpenAsync(envelope, "application/pkcs7-mime");

        Assert.Equal(Marker, Encoding.ASCII.GetString(bytes));
        Assert.Equal("application/pdf", contentType);
    }

    [Fact]
    public async Task An_envelope_for_another_composite_key_refuses_rather_than_returning_the_bytes()
    {
        using var addressee = SoftwareCompositeKey.Generate();
        using var addresseeCertificate = CompositeCertificate(addressee);
        addressee.AttachCertificate(addresseeCertificate.ExportCertificatePem());
        using var mine = SoftwareCompositeKey.Generate();
        using var mineCertificate = CompositeCertificate(mine);
        mine.AttachCertificate(mineCertificate.ExportCertificatePem());

        EnvelopeOpener.Keys = () => [];
        EnvelopeOpener.CardCertificatesSeen = () => [];
        EnvelopeOpener.CompositeKeys = () => [mine];
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([EnrolledKey.Of(addresseeCertificate, "Office key")]));

        var envelope = Wrapped(Alcifra.Messenger.Client.ConversationKeys.SealTo(
            SmimeEnvelope.Part(Encoding.ASCII.GetBytes(Marker), "application/pdf"), [addresseeCertificate]));

        var thrown = await Assert.ThrowsAsync<EnvelopeStaysSealedException>(() =>
            EnvelopeOpener.OpenAsync(envelope, "application/pkcs7-mime"));
        Assert.Equal(SealedContentState.Sealed, thrown.Outcome.State);
    }

    // A stored envelope addressed to the composite key is range-decrypted through the same key (#2316, option 1): the
    // KEM arm opens the content key once, then only the requested range is fetched and decrypted.
    [Fact]
    public async Task A_stored_composite_envelope_is_range_decrypted_with_the_composite_key()
    {
        using var key = SoftwareCompositeKey.Generate();
        using var certificate = CompositeCertificate(key);
        key.AttachCertificate(certificate.ExportCertificatePem());
        EnvelopeOpener.Keys = () => [];
        EnvelopeOpener.CardCertificatesSeen = () => [];
        EnvelopeOpener.CompositeKeys = () => [key];
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([EnrolledKey.Of(certificate, "Office key")]));
        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);
        var envelope = Alcifra.Messenger.Client.ConversationKeys.SealTo(payload, [certificate]);

        using var reader = await EnvelopeOpener.OpenRangeAsync(new MemoryEnvelopeSource(envelope), EnvelopePayloadKind.Raw);

        Assert.NotNull(reader);
        Assert.Equal(payload.LongLength, reader!.Length);
        Assert.Equal(payload.AsSpan(20_000, 4096).ToArray(), await reader.ReadAsync(20_000, 4096));
    }

    private sealed class MemoryEnvelopeSource(byte[] content) : IRandomAccessSource
    {
        public long Length => content.LongLength;

        public Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default) =>
            Task.FromResult(content.AsSpan((int)offset, length).ToArray());
    }

    [Fact]
    public void The_store_round_trips_issued_keys_and_skips_the_rest()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"composite-store-{Guid.NewGuid():N}");
        var original = CompositeKeyStore.Folder;
        CompositeKeyStore.Folder = () => folder;
        try
        {
            using var issued = SoftwareCompositeKey.Generate();
            using var certificate = CompositeCertificate(issued);
            issued.AttachCertificate(certificate.ExportCertificatePem());
            CompositeKeyStore.Save(issued);

            // A key the authority never issued opens nothing, and a foreign file is not a key at all: both are skipped.
            using var unissued = SoftwareCompositeKey.Generate();
            CompositeKeyStore.Save(unissued, "never-issued.key");
            File.WriteAllText(Path.Combine(folder, "foreign.key"), "{ \"not\": \"a key\" }");

            var loaded = CompositeKeyStore.Load();

            var only = Assert.Single(loaded);
            Assert.Equal(issued.RawPublicKey, only.RawPublicKey);
            only.Dispose();
        }
        finally
        {
            CompositeKeyStore.Folder = original;
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// The sealed document as the server serves it: the S/MIME part around the bare CMS. A KEM envelope is refused by
    /// the platform's own decoder (its OtherRecipientInfo arm), so the bare bytes never reach <c>SmimeEnvelope.Unwrap</c>
    /// without this wrapper — the same path every strict-tier read takes in production.
    /// </summary>
    private static byte[] Wrapped(byte[] cms)
    {
        var message = new MimeMessage
        {
            Subject = "sealed",
            Body = new ApplicationPkcs7Mime(SecureMimeType.EnvelopedData, new MemoryStream(cms)),
        };
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    /// <summary>A certificate carrying the key's composite SPKI — the shape the CA issues (CA ADR 0007).</summary>
    private static X509Certificate2 CompositeCertificate(SoftwareCompositeKey key)
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = Name();

        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                tbs.WriteInteger(2);
            }

            tbs.WriteInteger(RandomNumberGenerator.GetInt32(1, int.MaxValue));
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
                WriteAlgorithm(tbs, SoftwareCompositeKey.AlgorithmOid);
                tbs.WriteBitString(key.RawPublicKey);
            }
        }

        var tbsBytes = tbs.Encode();
        var signature = signingKey.SignData(tbsBytes, HashAlgorithmName.SHA256);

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
                writer.WriteObjectIdentifier("2.5.4.3");
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, "composite test");
            }
        }

        return writer.Encode();
    }
}
