using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// A video or a sound in the preview (#2036): where this build has the operating system's player, the bytes go to it from
// memory and nothing else is shown; where it has none, the type stays unsupported, as ADR 0967 left it. The player itself
// is a native view no headless test can drive (Program's --play-check proves it on a Mac); what is tested here is the one
// switch in the view model that decides between the two, and that a reset stops the player (its media goes).
public class DesktopMediaPreviewTests
{
    // The first bytes of an MP4 ("ftyp" at offset 4): enough for the kind sniffers to see no PDF, image or text.
    private static readonly byte[] Mp4 = [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D];

    [Fact]
    public async Task Without_a_player_a_video_stays_unsupported()
    {
        var was = MediaPlayback.Available;
        MediaPlayback.Available = false;
        try
        {
            var vm = new PreviewViewModel(new TestShell());
            Assert.False(await vm.ShowContentAsync(Mp4, "video/mp4"));
            Assert.Null(vm.Media);
            Assert.False(vm.HasPreview);
            Assert.Contains("not supported", vm.PreviewPlaceholder);
        }
        finally
        {
            MediaPlayback.Available = was;
        }
    }

    [Fact]
    public async Task With_a_player_a_video_is_handed_to_it_from_memory_and_a_reset_takes_it_away()
    {
        var was = MediaPlayback.Available;
        MediaPlayback.Available = true;
        try
        {
            var vm = new PreviewViewModel(new TestShell());
            Assert.True(await vm.ShowContentAsync(Mp4, "video/mp4; codecs=avc1"));
            Assert.NotNull(vm.Media);
            Assert.Equal(Mp4, await vm.Media!.Bytes.ReadAsync(0, Mp4.Length, CancellationToken.None));
            Assert.Equal("public.mpeg-4", vm.Media.Identifier);
            Assert.True(vm.HasPreview);
            Assert.Null(vm.PreviewPlaceholder);
            Assert.True(vm.ContentWasEnveloped, "content shown from memory is what the card's removal discards");

            vm.Reset("Select a document.");
            Assert.Null(vm.Media);
            Assert.False(vm.HasPreview);
        }
        finally
        {
            MediaPlayback.Available = was;
        }
    }

    [Fact]
    public async Task A_type_the_phone_does_not_play_is_not_played_here_either()
    {
        var was = MediaPlayback.Available;
        MediaPlayback.Available = true;
        try
        {
            var vm = new PreviewViewModel(new TestShell());
            Assert.False(await vm.ShowContentAsync([0x1A, 0x45, 0xDF, 0xA3], "video/webm"));
            Assert.Null(vm.Media);
        }
        finally
        {
            MediaPlayback.Available = was;
        }
    }
}

// A document's video is read from storage a range at a time, as the player asks (owner, 2026-11-11): the preview hands the
// player a ranged source over the version's presigned address, so playback starts without the whole file. Against the
// real stack, whose object storage answers ranges as S3 does.
[Collection(UiCollection.Name)]
public class DesktopMediaStreamingTests(SelfHostedAppFixture app)
{
    [Fact]
    public async Task A_documents_video_is_read_by_ranges_from_storage_not_whole()
    {
        DesktopClientOptions.ApiBaseUrl = app.BaseUrl;
        var api = new AlcifraApiClient(await Ui.GetUserTokenAsync(app.BaseUrl));
        var repo = (await api.Documents.GetRepositoriesAsync()).Single(n => n.Name == "Demo Repository");
        var video = new byte[3 * 1024 * 1024 + 17];
        Random.Shared.NextBytes(video);
        "\0\0\0\x18ftypisom"u8.CopyTo(video);
        var id = await api.Documents.UploadFileAsync(repo.Href("children"), $"clip-{Guid.NewGuid():N}.mp4", video, allowDuplicate: true);
        var row = (await api.Documents.GetChildrenAsync(repo.Href("children"))).Single(n => n.Id == id);
        var preview = await api.Documents.GetPreviewAsync(row.Href("versions"));

        var ranged = await RangedMediaBytes.OpenAsync(preview.DownloadUrl!);
        Assert.NotNull(ranged);
        Assert.Equal(video.LongLength, ranged!.Length);
        Assert.Equal(video.AsSpan(2 * 1024 * 1024, 4096).ToArray(), await ranged.ReadAsync(2 * 1024 * 1024, 4096, CancellationToken.None));

        var was = MediaPlayback.Available;
        MediaPlayback.Available = true;
        try
        {
            var vm = new PreviewViewModel(new TestShell()) { Api = api };
            await vm.RenderAsync(preview);
            Assert.IsType<RangedMediaBytes>(vm.Media!.Bytes);
            Assert.Equal("public.mpeg-4", vm.Media.Identifier);
        }
        finally
        {
            MediaPlayback.Available = was;
        }
    }
}

// A SEALED video (a Sealed document whose inner part is video/mp4) is range-decrypted straight from its stored envelope
// (#2316, option 1): the stored object is the CMS envelope, the content key is unwrapped once from the signed-in user's
// admitted key, and a range read fetches a slice of the envelope rather than the whole file. Against the real stack,
// with the envelope written by the product's own sealer.
[Collection(UiCollection.Name)]
public class DesktopSealedMediaStreamingTests(SelfHostedAppFixture app) : IDisposable
{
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
    public async Task A_sealed_video_document_plays_from_ranges_of_its_stored_envelope()
    {
        DesktopClientOptions.ApiBaseUrl = app.BaseUrl;
        var api = new AlcifraApiClient(await Ui.GetUserTokenAsync(app.BaseUrl));
        var repo = (await api.Documents.GetRepositoriesAsync()).Single(n => n.Name == "Demo Repository");
        var video = new byte[2 * 1024 * 1024 + 17];
        Random.Shared.NextBytes(video);
        "\0\0\0\x18ftypisom"u8.CopyTo(video);
        using var readerKey = NewCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(readerKey.RawData);
        var envelope = SealedDocument.Seal(video, "video/mp4", [publicKey], "clip.mp4");
        var id = await api.Documents.UploadSealedDocumentAsync(repo.Href("children"), $"clip-{Guid.NewGuid():N}.p7m", envelope);
        var row = (await api.Documents.GetChildrenAsync(repo.Href("children"))).Single(n => n.Id == id);
        var preview = await api.Documents.GetPreviewAsync(row.Href("versions"));
        EnvelopeOpener.Keys = () => [readerKey];
        EnvelopeOpener.CompositeKeys = () => [];
        var enrolled = EnrolledKey.Of(publicKey, "Office key");
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([enrolled]));

        var was = MediaPlayback.Available;
        MediaPlayback.Available = true;
        try
        {
            var vm = new PreviewViewModel(new TestShell()) { Api = api };
            await vm.RenderAsync(preview);

            var media = Assert.IsType<PlayableMedia>(vm.Media);
            Assert.Equal("public.mpeg-4", media.Identifier);
            var ranged = Assert.IsType<RangeEnvelopeMedia>(media.Bytes);
            Assert.Equal("video/mp4", ranged.MimeContentType);
            Assert.Equal(video.LongLength, ranged.Length);
            Assert.Equal(video.AsSpan(1024 * 1024, 4096).ToArray(),
                await ranged.ReadAsync(1024 * 1024, 4096, CancellationToken.None));
            Assert.Null(vm.PreviewPlaceholder);
        }
        finally
        {
            MediaPlayback.Available = was;
        }
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN=sealed-video-{Guid.NewGuid():N}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12, "t"), "t", X509KeyStorageFlags.Exportable);
    }
}
