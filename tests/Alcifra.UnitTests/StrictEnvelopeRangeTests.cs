using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Keys.Envelopes;

namespace Alcifra.UnitTests;

// The real strict-tier S/MIME shape, produced by SmimeMessageEnveloper, is range-readable (#3024): the local path
// seals a base64 MIME part, the at-rest service path wraps a raw-body MIME inner part, and both arrive as a .p7m
// S/MIME message whose base64 body EnvelopeRangeSource unwraps to the bare CMS.
public sealed class StrictEnvelopeRangeTests
{
    [Fact]
    public async Task A_locally_enveloped_strict_document_is_range_readable()
    {
        using var certificate = SelfSigned();
        var payload = Payload(150_000);
        var byteWise = payload;

        // TryEnvelopeDocument decrypts nothing; the certificate's public part is all the enveloper needs.
        var publicKey = X509CertificateLoader.LoadCertificate(certificate.RawData);
        using var readerKey = X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12, "t"), "t");
        var enveloped = new Alcifra.Infrastructure.Encryption.SmimeMessageEnveloper(
            NullLogger<Alcifra.Infrastructure.Encryption.SmimeMessageEnveloper>.Instance)
            .TryEnvelopeDocument(byteWise, "video/mp4", "clip.mp4", from: null, [certificate.ExportCertificatePem()]);
        Assert.NotNull(enveloped);

        await AssertReadableAsync(enveloped!, readerKey, payload);
        publicKey.Dispose();
    }

    [Fact]
    public async Task A_service_wrapped_strict_document_with_raw_body_mime_is_range_readable()
    {
        using var certificate = SelfSigned();
        var payload = Payload(150_000);
        var inner = RawBodyMime(payload);
        var cms = EnvelopeSealer.SealTo(inner, [certificate]);
        var enveloped = new Alcifra.Infrastructure.Encryption.SmimeMessageEnveloper(
            NullLogger<Alcifra.Infrastructure.Encryption.SmimeMessageEnveloper>.Instance)
            .TryWrapEnvelope(cms, "clip.mp4", from: null, [certificate.ExportCertificatePem()]);
        Assert.NotNull(enveloped);

        await AssertReadableAsync(enveloped!, certificate, payload);
    }

    private static async Task AssertReadableAsync(byte[] smime, X509Certificate2 keyCertificate, byte[] payload)
    {
        var prepared = await EnvelopeRangeSource.PrepareAsync(new Source(smime));
        Assert.True(prepared.IsSmime);
        Assert.NotNull(EnvelopeHeader.TryParse(prepared.Prefix, prepared.Cms.Length));
        using var key = new CertificateEnvelopeKey(keyCertificate);
        using var opened = EnvelopeOpener.OpenContentKey(prepared.Prefix, key);
        using var reader = await EnvelopeRangeReader.OpenAsync(
            prepared.Cms, opened, EnvelopePayloadKind.MimeBase64, prepared.Prefix);

        Assert.Equal(payload.LongLength, reader.Length);
        Assert.Equal("video/mp4", reader.MimeContentType);
        Assert.Equal(payload.AsSpan(0, 4096).ToArray(), await reader.ReadAsync(0, 4096));
        Assert.Equal(payload.AsSpan(75_000, 4096).ToArray(), await reader.ReadAsync(75_000, 4096));
        Assert.Equal(payload.AsSpan(payload.Length - 32, 32).ToArray(), await reader.ReadAsync(payload.Length - 32, 32));
    }

    private static byte[] RawBodyMime(byte[] content)
    {
        var header = Encoding.ASCII.GetBytes(
            "Content-Type: video/mp4; name=\"clip.mp4\"\r\n" +
            "Content-Disposition: attachment; filename=\"clip.mp4\"\r\n\r\n");
        return [.. header, .. content];
    }

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        new Random(1337 + length).NextBytes(bytes);
        return bytes;
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=strict-range", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12, "t"), "t", X509KeyStorageFlags.Exportable);
    }

    private sealed class Source(byte[] content) : IRandomAccessSource
    {
        public long Length => content.LongLength;

        public Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default) =>
            Task.FromResult(content.AsSpan((int)offset, length).ToArray());
    }
}
