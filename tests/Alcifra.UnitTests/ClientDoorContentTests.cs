using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.UnitTests;

// The signed door's CLIENT half (#2710, slice 7's adoption): a version that advertises `envelopeDoor` is fetched by
// minting at our own installation (authenticated) and presenting the door at the encryption service (ANONYMOUS — no
// user token may cross that origin), and the envelope opens through the one funnel.
// The static ApiClientSettings are shared by every test host, so this runs in the settings collection (one class at a
// time) like every other test that sets them.
[Collection(Alcifra.UnitTests.ApiClient.ApiClientSettingsCollection.Name)]
public class ClientDoorContentTests : IDisposable
{
    private readonly HttpClient? _originalAuthenticated = ApiCore.Authenticated;
    private readonly HttpClient _originalAnonymous = ApiCore.Anonymous;
    private readonly IEnvelopeOpener _originalOpener = ApiClientSettings.EnvelopeOpener;
    private readonly ITokenSessionStore _originalSessions = ApiClientSettings.Sessions;

    [Fact]
    public async Task A_door_fetch_mints_authenticated_presents_anonymously_and_opens_the_envelope()
    {
        var calls = new List<(string Method, string Uri, string? Authorization, string Body)>();
        var mint = Scripted(calls, request => request.RequestUri!.AbsolutePath == "/api/documents/d/versions/v/envelope-door"
            ? Json(HttpStatusCode.OK, """{"door":"the-door","serviceUrl":"http://service.example/api/door/envelope"}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var service = Scripted(calls, request =>
        {
            // THE ASSERTION THAT MATTERS: the service side answers the envelope, and NO token reached it.
            Assert.Equal("http://service.example/api/door/envelope", request.RequestUri!.ToString());
            Assert.Null(request.Headers.Authorization);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal("the-door", body.RootElement.GetProperty("door").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes("SEALED-BYTES")) { Headers = { ContentType = MediaTypeHeaderValue.Parse("application/pkcs7-mime") } },
            };
        });

        ApiCore.Anonymous = service;
        ApiClientSettings.EnvelopeOpener = new StubOpener();
        ApiClientSettings.Sessions = new InMemoryTokenSessionStore();

        mint.BaseAddress = new Uri("http://installation.example/");
        mint.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        ApiCore.Authenticated = mint;

        var (bytes, contentType, enveloped, _) = await ApiCore.ReadNamedContentAsync(
            "/api/documents/d/versions/v/enveloped-content", "http://installation.example/api/documents/d/versions/v/envelope-door");

        Assert.Equal("OPENED", Encoding.ASCII.GetString(bytes));
        Assert.Equal("application/pdf", contentType);
        Assert.True(enveloped);
        Assert.Contains(calls, c => c.Method == "POST" && c.Uri.EndsWith("/envelope-door", StringComparison.Ordinal) && c.Authorization == "Bearer test-token");
        Assert.Contains(calls, c => c.Method == "POST" && c.Uri == "http://service.example/api/door/envelope" && c.Authorization is null);
        // The enveloped-content address itself was never requested: the door REPLACES it, not rides beside it.
        Assert.DoesNotContain(calls, c => c.Uri.Contains("enveloped-content", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_inline_read_mints_the_door_for_the_inline_object()
    {
        // #3064: the preview rel's address says inline=true, and the door mint takes the same query — without it
        // the door names the ORIGINAL object, so a converted document's preview arrived as its original bytes.
        var calls = new List<(string Method, string Uri, string? Authorization, string Body)>();
        var mint = Scripted(calls, request => request.RequestUri!.AbsolutePath == "/api/documents/d/versions/v/envelope-door"
            ? Json(HttpStatusCode.OK, """{"door":"the-door","serviceUrl":"http://service.example/api/door/envelope"}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var service = Scripted(calls, request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes("SEALED-BYTES")) { Headers = { ContentType = MediaTypeHeaderValue.Parse("application/pkcs7-mime") } },
        });

        ApiCore.Anonymous = service;
        ApiClientSettings.EnvelopeOpener = new StubOpener();
        ApiClientSettings.Sessions = new InMemoryTokenSessionStore();
        mint.BaseAddress = new Uri("http://installation.example/");
        mint.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        ApiCore.Authenticated = mint;

        var (bytes, contentType, enveloped) = await ApiCore.ReadContentAsync(
            "/api/documents/d/versions/v/enveloped-content?inline=true",
            "http://installation.example/api/documents/d/versions/v/envelope-door", inline: true);

        Assert.Equal("OPENED", Encoding.ASCII.GetString(bytes));
        Assert.Equal("application/pdf", contentType);
        Assert.True(enveloped);
        Assert.Contains(calls, c => c.Method == "POST"
            && c.Uri.EndsWith("/envelope-door?inline=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_door_href_the_read_stays_the_ordinary_funnel()
    {
        var calls = new List<(string Method, string Uri, string? Authorization, string Body)>();
        ApiCore.Anonymous = Scripted(calls, request =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("PLAIN", Encoding.ASCII, "application/pdf") });
        ApiClientSettings.EnvelopeOpener = new StubOpener();

        var (bytes, contentType) = await ApiCore.GetContentAsync("http://installation.example/api/documents/d/x");

        Assert.Equal("PLAIN", Encoding.ASCII.GetString(bytes));
        Assert.Equal("application/pdf", contentType);
    }

    public void Dispose()
    {
        ApiCore.Authenticated = _originalAuthenticated;
        ApiCore.Anonymous = _originalAnonymous;
        ApiClientSettings.EnvelopeOpener = _originalOpener;
        ApiClientSettings.Sessions = _originalSessions;
    }

    private static HttpClient Scripted(List<(string, string, string?, string)> calls, Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(new Handler(calls, answer));

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(List<(string, string, string?, string)> calls, Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            calls.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
            return Task.FromResult(answer(request));
        }
    }

    private sealed class StubOpener : IEnvelopeOpener
    {
        public Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType)
        {
            Assert.Equal("application/pkcs7-mime", contentType);
            Assert.Equal("SEALED-BYTES", Encoding.ASCII.GetString(envelope));
            return Task.FromResult((Encoding.ASCII.GetBytes("OPENED"), "application/pdf"));
        }

        public Task<(byte[] Bytes, string ContentType, string? FileName)> OpenNamedAsync(byte[] envelope, string contentType) =>
            OpenAsync(envelope, contentType).ContinueWith(t => (t.Result.Bytes, t.Result.ContentType, (string?)null));
    }
}
