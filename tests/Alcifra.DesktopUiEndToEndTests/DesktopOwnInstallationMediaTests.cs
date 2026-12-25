using System.Net;
using System.Net.Http.Headers;
using Alcifra.ApiClient;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;

namespace Alcifra.UiEndToEndTests;

// The desktop plays a document's video or sound by ranges (#2036): presigned storage always answered; with the
// at-rest token door on our own installation now also ranged (ADR 1255), instead of being read whole. The client
// choice follows the destination — bearer to our own installation, never to a presigned address off it — and a
// response that is a CMS envelope (the strict tier's route) stays declined for the whole-file opener.
[Collection(UiCollection.Name)]
public sealed class DesktopOwnInstallationMediaTests : IDisposable
{
    private const string Installation = "http://range.test";
    private readonly string _apiRoot = DesktopClientOptions.ApiBaseUrl;
    private readonly HttpClient _anonymous = ApiCore.Anonymous;
    private readonly HttpClient? _authenticated = ApiCore.Authenticated;
    private readonly List<HttpClient> _owned = [];

    public void Dispose()
    {
        DesktopClientOptions.ApiBaseUrl = _apiRoot;
        ApiCore.Anonymous = _anonymous;
        ApiCore.Authenticated = _authenticated;
        foreach (var client in _owned)
        {
            client.Dispose();
        }
    }

    [Fact]
    public async Task An_own_installation_token_door_is_range_read_with_the_signed_in_client()
    {
        DesktopClientOptions.ApiBaseUrl = Installation;
        var payload = Payload(4096);
        var owner = new RangeHandler(payload);
        var outsider = new RefusingHandler();
        ApiCore.Authenticated = Track(new HttpClient(owner) { BaseAddress = new Uri(Installation) });
        ApiCore.Anonymous = Track(new HttpClient(outsider));

        var ranged = await RangedMediaBytes.OpenAsync("/api/encrypted-content?t=token");

        Assert.NotNull(ranged);
        Assert.Equal(payload.LongLength, ranged!.Length);
        Assert.Equal(payload.AsSpan(1000, 64).ToArray(), await ranged.ReadAsync(1000, 64, CancellationToken.None));
        Assert.NotEmpty(owner.Requests);
        Assert.Empty(outsider.Requests);
        Assert.All(owner.Requests, request => Assert.NotNull(request.Headers.Range));
        Assert.Contains("encrypted-content", owner.Requests[0].RequestUri!.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_own_installation_token_door_works_anonymously_when_nobody_is_signed_in()
    {
        DesktopClientOptions.ApiBaseUrl = Installation;
        var payload = Payload(1024);
        var tokenDoor = new RangeHandler(payload);
        ApiCore.Authenticated = null;
        ApiCore.Anonymous = Track(new HttpClient(tokenDoor));

        var ranged = await RangedMediaBytes.OpenAsync("/api/encrypted-content?t=token");

        Assert.NotNull(ranged);
        Assert.Equal(payload.AsSpan(300, 32).ToArray(), await ranged!.ReadAsync(300, 32, CancellationToken.None));
        Assert.NotEmpty(tokenDoor.Requests);
    }

    [Fact]
    public async Task An_own_installation_enveloped_response_is_declined_for_the_whole_file_opener()
    {
        DesktopClientOptions.ApiBaseUrl = Installation;
        var enveloped = new RangeHandler(Payload(512), "application/pkcs7-mime");
        ApiCore.Authenticated = Track(new HttpClient(enveloped) { BaseAddress = new Uri(Installation) });
        ApiCore.Anonymous = Track(new HttpClient(new RefusingHandler()));

        Assert.Null(await RangedMediaBytes.OpenAsync("/api/documents/x/versions/y/enveloped-content"));
    }

    [Fact]
    public async Task A_presigned_address_away_from_the_installation_never_receives_the_bearer()
    {
        DesktopClientOptions.ApiBaseUrl = Installation;
        var payload = Payload(2048);
        var storage = new RangeHandler(payload);
        var signedIn = new RefusingHandler();
        ApiCore.Authenticated = Track(new HttpClient(signedIn) { BaseAddress = new Uri(Installation) });
        ApiCore.Anonymous = Track(new HttpClient(storage));

        var ranged = await RangedMediaBytes.OpenAsync("https://objects.example/bucket/key?X-Amz-Signature=sig");

        Assert.NotNull(ranged);
        Assert.Equal(payload.AsSpan(10, 20).ToArray(), await ranged!.ReadAsync(10, 20, CancellationToken.None));
        Assert.NotEmpty(storage.Requests);
        Assert.Empty(signedIn.Requests);
    }

    private HttpClient Track(HttpClient client)
    {
        _owned.Add(client);
        return client;
    }

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        new Random(1337 + length).NextBytes(bytes);
        return bytes;
    }

    private sealed class RangeHandler(byte[] content, string contentType = "application/octet-stream") : HttpMessageHandler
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
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, content.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        }
    }
}
