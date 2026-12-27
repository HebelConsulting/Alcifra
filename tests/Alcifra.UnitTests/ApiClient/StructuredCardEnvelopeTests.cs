using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.UnitTests.ApiClient;

// #3064's follow-up: on a tenant whose doors refuse plaintext the structured cards travel as CMS envelopes addressed
// to the reader's certificates, and StructuredEditorClient opens them through the same opener as document content —
// one read, so the card shows on a strict tenant as it does on an ordinary one. A host without a key (the browser)
// reads no card there, which is what the 409 refusal it replaces used to read as.
[Collection(ApiClientSettingsCollection.Name)]
public sealed class StructuredCardEnvelopeTests : ApiClientSettingsTest
{
    [Fact]
    public async Task A_card_served_as_an_envelope_is_opened_and_parsed_like_a_plain_one()
    {
        var accepts = new List<string>();
        var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/documents/d/appointment")
            {
                accepts.Add(string.Join(",", request.Headers.Accept.Select(a => a.MediaType)));
            }

            return request.RequestUri.AbsolutePath switch
            {
                "/api/documents/d" => Json("""{"links":[{"rel":"appointment","href":"/api/documents/d/appointment","method":"GET"}]}"""),
                "/api/documents/d/appointment" => Envelope("SEALED-CARD", "\"token-1\""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var core = ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });
        var editor = new StructuredEditorClient(core, new DocumentsClient(core, () => throw new InvalidOperationException("no reminders here")));
        ApiClientSettings.EnvelopeOpener = new StubOpener("""{"summary":"Board meeting","canEdit":false,"links":[]}""");

        var loaded = await editor.ReadAsync("/api/documents/d", "appointment", e => e.GetProperty("summary").GetString()!);

        Assert.NotNull(loaded);
        Assert.Equal("Board meeting", loaded.Value);
        Assert.False(loaded.CanEdit);
        Assert.Equal("\"token-1\"", loaded.ETag);
        // The card request accepts a CMS envelope beside JSON: the signal a strict tenant answers enveloped.
        Assert.Contains("application/pkcs7-mime", Assert.Single(accepts));
    }

    [Fact]
    public async Task A_host_with_no_opener_reads_no_card_rather_than_failing()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/documents/d" => Json("""{"links":[{"rel":"appointment","href":"/api/documents/d/appointment","method":"GET"}]}"""),
            "/api/documents/d/appointment" => Envelope("SEALED-CARD", "\"token-1\""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var core = ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });
        var editor = new StructuredEditorClient(core, new DocumentsClient(core, () => throw new InvalidOperationException("no reminders here")));
        ApiClientSettings.EnvelopeOpener = new NoKeyOpener();

        Assert.Null(await editor.ReadAsync("/api/documents/d", "appointment", e => e.GetProperty("summary").GetString()!));
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Envelope(string body, string etag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes(body)) { Headers = { ContentType = MediaTypeHeaderValue.Parse("application/pkcs7-mime") } },
        };
        response.Headers.ETag = new EntityTagHeaderValue(etag);
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }

    private sealed class StubOpener(string json) : IEnvelopeOpener
    {
        public Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType) =>
            throw new InvalidOperationException("named opening expected");

        public Task<(byte[] Bytes, string ContentType, string? FileName)> OpenNamedAsync(byte[] envelope, string contentType)
        {
            Assert.Equal("application/pkcs7-mime", contentType);
            return Task.FromResult((Encoding.UTF8.GetBytes(json), "application/json", (string?)null));
        }
    }

    private sealed class NoKeyOpener : IEnvelopeOpener
    {
        public Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType) =>
            throw new InvalidOperationException("This client was served an encrypted envelope and has no way to open it configured.");
    }
}
