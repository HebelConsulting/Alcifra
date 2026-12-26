using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Keys.Envelopes;
using MimeKit;
using MimeKit.Cryptography;
using Alcifra.Messenger.Client;
using Alcifra.Messenger.Client.Display;
using EnvelopeOpener = Alcifra.ApiClient.Offline.EnvelopeOpener;

namespace Alcifra.UiEndToEndTests;

// Range decryption of stored envelopes (#2316, option 1) through the desktop's opener and media sources: a sealed
// document is read through its MIME base64 layer and a Messages file raw, with the signed-in user's admitted keys;
// an at-rest token door on the installation's own address serves the same bare CMS envelope by ranges (ADR 1255).
[Collection(UiCollection.Name)]
public sealed class DesktopEnvelopeRangeTests : IDisposable
{
    private const string Installation = "http://range.test";
    private readonly Func<X509Certificate2Collection> _keys = EnvelopeOpener.Keys;
    private readonly Func<IReadOnlyList<SoftwareCompositeKey>> _composite = EnvelopeOpener.CompositeKeys;
    private readonly Func<CancellationToken, Task<EnrolledKeysAnswer>> _signedIn = EnvelopeOpener.SignedIn;
    private readonly string _apiRoot = DesktopClientOptions.ApiBaseUrl;

    public void Dispose()
    {
        EnvelopeOpener.Keys = _keys;
        EnvelopeOpener.CompositeKeys = _composite;
        EnvelopeOpener.SignedIn = _signedIn;
        DesktopClientOptions.ApiBaseUrl = _apiRoot;
    }

    [Fact]
    public async Task A_sealed_video_is_range_decrypted_through_its_mime_framing()
    {
        var payload = Payload(200_000);
        using var readerKey = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
        Admitting(readerKey);
        var envelope = SealedDocument.Seal(payload, "video/mp4", [publicKey], "clip.mp4");
        var source = new MemorySource(envelope);
        using var reader = await EnvelopeOpener.OpenRangeAsync(source, EnvelopePayloadKind.MimeBase64);

        Assert.NotNull(reader);
        Assert.Equal(payload.LongLength, reader!.Length);
        Assert.Equal("video/mp4", reader.MimeContentType);
        Assert.Equal(payload.AsSpan(100_000, 4096).ToArray(), await reader.ReadAsync(100_000, 4096));
        Assert.Equal(payload.AsSpan(payload.Length - 32, 32).ToArray(), await reader.ReadAsync(payload.Length - 32, 32));
    }

    [Fact]
    public async Task A_messages_file_envelope_is_range_decrypted_raw()
    {
        var payload = Payload(50_000);
        using var readerKey = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
        Admitting(readerKey);
        var envelope = ConversationKeys.SealTo(payload, [publicKey]);
        var source = new MemorySource(envelope);
        using var reader = await EnvelopeOpener.OpenRangeAsync(source, EnvelopePayloadKind.Raw);

        Assert.NotNull(reader);
        Assert.Null(reader!.MimeContentType);
        Assert.Equal(payload, await reader.ReadAsync(0, payload.Length));
    }

    [Fact]
    public async Task An_envelope_addressed_to_no_admitted_key_present_is_refused_as_sealed()
    {
        using var addressee = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(addressee.RawData);
        var envelope = SealedDocument.Seal(Payload(1000), "video/mp4", [publicKey]);
        EnvelopeOpener.Keys = () => [];
        EnvelopeOpener.CompositeKeys = () => [];
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([EnrolledKey.Of(publicKey, "Office key")]));

        var refused = await Assert.ThrowsAsync<EnvelopeStaysSealedException>(() =>
            EnvelopeOpener.OpenRangeAsync(new MemorySource(envelope), EnvelopePayloadKind.MimeBase64));

        Assert.Equal(SealedContentState.Sealed, refused.Outcome.State);
    }

    [Fact]
    public async Task A_key_the_range_reader_cannot_use_declines_for_the_whole_path()
    {
        using var addressee = NewCertificate();
        using var publicOnly = X509CertificateLoader.LoadCertificate(addressee.RawData);
        var envelope = SealedDocument.Seal(Payload(1000), "video/mp4", [publicOnly]);
        EnvelopeOpener.Keys = () => [publicOnly];
        EnvelopeOpener.CompositeKeys = () => [];
        var enrolled = EnrolledKey.Of(publicOnly, "Office key");
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([enrolled]));

        Assert.Null(await EnvelopeOpener.OpenRangeAsync(new MemorySource(envelope), EnvelopePayloadKind.MimeBase64));
    }

    [Fact]
    public async Task An_address_on_the_installations_token_door_opens_a_sealed_video_by_ranges()
    {
        var payload = Payload(200_000);
        using var readerKey = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
        Admitting(readerKey);
        var envelope = SealedDocument.Seal(payload, "video/mp4", [publicKey], "clip.mp4");
        var tokenDoor = new RangeHandler(envelope);
        var previousAnonymous = ApiCore.Anonymous;
        var previousAuthenticated = ApiCore.Authenticated;
        var signedIn = new HttpClient(tokenDoor) { BaseAddress = new Uri(Installation) };
        var anonymous = new HttpClient(new RefusingHandler());
        DesktopClientOptions.ApiBaseUrl = Installation;
        ApiCore.Authenticated = signedIn;
        ApiCore.Anonymous = anonymous;
        try
        {
            using var media = await RangeEnvelopeMedia.OpenAsync(
                $"{Installation}/api/encrypted-content?t=token", EnvelopePayloadKind.MimeBase64);

            Assert.NotNull(media);
            Assert.Equal("video/mp4", media!.MimeContentType);
            Assert.Equal(payload.LongLength, media.Length);
            Assert.Equal(payload.AsSpan(100_000, 4096).ToArray(), await media.ReadAsync(100_000, 4096, CancellationToken.None));
            Assert.NotEmpty(tokenDoor.Requests);
        }
        finally
        {
            ApiCore.Anonymous = previousAnonymous;
            ApiCore.Authenticated = previousAuthenticated;
            signedIn.Dispose();
            anonymous.Dispose();
        }
    }

    [Fact]
    public async Task An_own_installation_strict_enveloped_route_opens_a_media_envelope_by_ranges()
    {
        var payload = Payload(200_000);
        using var readerKey = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
        Admitting(readerKey);
        var smime = SmimeMessage(EnvelopeSealer.SealTo(RawBodyMime(payload), [publicKey]));
        var door = new RangeHandler(smime);
        var previousAnonymous = ApiCore.Anonymous;
        var previousAuthenticated = ApiCore.Authenticated;
        var signedIn = new HttpClient(door) { BaseAddress = new Uri(Installation) };
        var anonymous = new HttpClient(new RefusingHandler());
        DesktopClientOptions.ApiBaseUrl = Installation;
        ApiCore.Authenticated = signedIn;
        ApiCore.Anonymous = anonymous;
        try
        {
            using var media = await RangeEnvelopeMedia.OpenAsync(
                $"{Installation}/api/documents/x/versions/y/enveloped-content", EnvelopePayloadKind.MimeBase64);

            Assert.NotNull(media);
            Assert.Equal("video/mp4", media!.MimeContentType);
            Assert.Equal(payload.LongLength, media.Length);
            Assert.Equal(payload.AsSpan(100_000, 4096).ToArray(), await media.ReadAsync(100_000, 4096, CancellationToken.None));
            Assert.NotEmpty(door.Requests);
        }
        finally
        {
            ApiCore.Anonymous = previousAnonymous;
            ApiCore.Authenticated = previousAuthenticated;
            signedIn.Dispose();
            anonymous.Dispose();
        }
    }

    [Fact]
    public async Task A_strict_smime_envelope_is_range_decrypted_through_its_outer_smime_framing()
    {
        var payload = Payload(200_000);
        using var readerKey = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
        Admitting(readerKey);
        var smime = SmimeMessage(EnvelopeSealer.SealTo(RawBodyMime(payload), [publicKey]));

        using var reader = await EnvelopeOpener.OpenRangeAsync(new MemorySource(smime), EnvelopePayloadKind.MimeBase64);

        Assert.NotNull(reader);
        Assert.Equal("video/mp4", reader!.MimeContentType);
        Assert.Equal(payload.LongLength, reader.Length);
        Assert.Equal(payload.AsSpan(100_000, 4096).ToArray(), await reader.ReadAsync(100_000, 4096));
        Assert.Equal(payload.AsSpan(payload.Length - 32, 32).ToArray(), await reader.ReadAsync(payload.Length - 32, 32));
    }

    [Fact]
    public async Task A_strict_media_preview_renders_from_ranges_through_the_sealed_stream_path()
    {
        var payload = Payload(200_000);
        using var readerKey = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
        Admitting(readerKey);
        var smime = SmimeMessage(EnvelopeSealer.SealTo(RawBodyMime(payload), [publicKey]));
        var door = new RangeHandler(smime);
        var previousAnonymous = ApiCore.Anonymous;
        var previousAuthenticated = ApiCore.Authenticated;
        var signedIn = new HttpClient(door) { BaseAddress = new Uri(Installation) };
        var anonymous = new HttpClient(new RefusingHandler());
        var wasAvailable = MediaPlayback.Available;
        DesktopClientOptions.ApiBaseUrl = Installation;
        ApiCore.Authenticated = signedIn;
        ApiCore.Anonymous = anonymous;
        MediaPlayback.Available = true;
        try
        {
            var vm = new PreviewViewModel(new TestShell()) { Api = new AlcifraApiClient("test-token") };
            ApiCore.Authenticated = signedIn; // the client's own constructor republishes itself; the ranged source uses this
            await vm.RenderAsync(new Preview(
                null, false, $"{Installation}/api/documents/x/versions/y/enveloped-content", null, null, ".mp4"));

            var media = Assert.IsType<PlayableMedia>(vm.Media);
            Assert.Equal("public.mpeg-4", media.Identifier);
            var ranged = Assert.IsType<RangeEnvelopeMedia>(media.Bytes);
            Assert.Equal("video/mp4", ranged.MimeContentType);
            Assert.Equal(payload.AsSpan(50_000, 2048).ToArray(), await ranged.ReadAsync(50_000, 2048, CancellationToken.None));
        }
        finally
        {
            MediaPlayback.Available = wasAvailable;
            ApiCore.Anonymous = previousAnonymous;
            ApiCore.Authenticated = previousAuthenticated;
            signedIn.Dispose();
            anonymous.Dispose();
        }
    }

    [Fact]
    public async Task A_malformed_smime_message_still_declines_for_the_whole_path()
    {
        var smime = System.Text.Encoding.ASCII.GetBytes(
            "Content-Type: application/pkcs7-mime; smime-type=enveloped-data; name=\"smime.p7m\"\r\n\r\nMIIBfake");
        var door = new RangeHandler(smime);
        var previousAnonymous = ApiCore.Anonymous;
        var previousAuthenticated = ApiCore.Authenticated;
        var signedIn = new HttpClient(door) { BaseAddress = new Uri(Installation) };
        var anonymous = new HttpClient(new RefusingHandler());
        DesktopClientOptions.ApiBaseUrl = Installation;
        ApiCore.Authenticated = signedIn;
        ApiCore.Anonymous = anonymous;
        try
        {
            Assert.Null(await RangeEnvelopeMedia.OpenAsync(
                $"{Installation}/api/documents/x/versions/y/enveloped-content", EnvelopePayloadKind.MimeBase64));
            Assert.NotEmpty(door.Requests);
        }
        finally
        {
            ApiCore.Anonymous = previousAnonymous;
            ApiCore.Authenticated = previousAuthenticated;
            signedIn.Dispose();
            anonymous.Dispose();
        }
    }

    [Fact]
    public async Task A_streamed_messages_file_plays_from_ranges_and_discarding_the_view_zeroes_the_key()
    {
        var was = MediaPlayback.Available;
        MediaPlayback.Available = true;
        try
        {
            var payload = Payload(12_000);
            using var readerKey = NewCertificate();
            using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
            Admitting(readerKey);
            var envelope = ConversationKeys.SealTo(payload, [publicKey]);
            using var reader = await EnvelopeOpener.OpenRangeAsync(new MemorySource(envelope), EnvelopePayloadKind.Raw);
            var opening = FileOpening.Of([], "clip.mp4", "video/mp4", filesStayInApp: false);

            var vm = MessengerFileViewModel.TryOpenStreamed(
                reader!, new SentFile("clip.mp4", "video/mp4"), opening, new MessengerDialogs(), new TestShell(), () => { });

            Assert.NotNull(vm);
            Assert.True(vm!.Shown);
            Assert.True(vm.Preview.ContentWasEnveloped);
            var media = Assert.IsType<PlayableMedia>(vm.Preview.Media);
            Assert.IsType<RangeEnvelopeMedia>(media.Bytes);
            Assert.Equal("public.mpeg-4", media.Identifier);
            Assert.Equal(payload.AsSpan(5000, 1000).ToArray(), await media.Bytes.ReadAsync(5000, 1000, CancellationToken.None));

            vm.Discard();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => media.Bytes.ReadAsync(0, 1, CancellationToken.None));
        }
        finally
        {
            MediaPlayback.Available = was;
        }
    }

    private static void Admitting(X509Certificate2 certificate)
    {
        EnvelopeOpener.Keys = () => [certificate];
        EnvelopeOpener.CompositeKeys = () => [];
        var enrolled = EnrolledKey.Of(certificate, "Office key");
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([enrolled]));
    }

    private static byte[] RawBodyMime(byte[] content)
    {
        var header = System.Text.Encoding.ASCII.GetBytes(
            "Content-Type: video/mp4; name=\"clip.mp4\"\r\n" +
            "Content-Disposition: attachment; filename=\"clip.mp4\"\r\n\r\n");
        return [.. header, .. content];
    }

    private static byte[] SmimeMessage(byte[] cms)
    {
        var message = new MimeMessage { Subject = "clip" };
        message.Body = new ApplicationPkcs7Mime(SecureMimeType.EnvelopedData, new MemoryStream(cms));
        using var output = new MemoryStream();
        message.WriteTo(output);
        return output.ToArray();
    }

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        new Random(1337 + length).NextBytes(bytes);
        return bytes;
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN=range-{Guid.NewGuid():N}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12, "t"), "t", X509KeyStorageFlags.Exportable);
    }

    private sealed class MemorySource(byte[] content) : IRandomAccessSource
    {
        public long Length => content.LongLength;

        public Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default) =>
            Task.FromResult(content.AsSpan((int)offset, length).ToArray());
    }

    private sealed class RangeHandler(byte[] content) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var range = request.Headers.Range?.Ranges.Single();
            var from = (int)(range?.From ?? 0);
            var to = (int)Math.Min(range?.To ?? content.Length - 1, content.Length - 1);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(content.AsSpan(from, to - from + 1).ToArray()),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pkcs7-mime");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, content.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
    }
}
