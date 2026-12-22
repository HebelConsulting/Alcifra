using System.Net;
using System.Text;
using System.Text.Json;
using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;

namespace Alcifra.UnitTests;

// The `alcifra exporter` helpers (ADR 1231, slice 1): resolving an exporter by what an operator has in hand,
// and refusing a private key before anything is sent.
public class ExporterCommandTests
{
    private const string Listing = """
        {
          "sourceExporters": [
            {
              "id": "11111111-1111-1111-1111-111111111111",
              "name": "Archive migration",
              "sourceSystem": "archive",
              "serviceAccountName": "archive-sync",
              "certificateThumbprint": "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789",
              "revokedAt": null
            },
            {
              "id": "22222222-2222-2222-2222-222222222222",
              "name": "Documents",
              "sourceSystem": "documents",
              "serviceAccountName": "sp-sync",
              "certificateThumbprint": "9999999999999999999999999999999999999999999999999999999999999999",
              "revokedAt": "2026-12-22T10:00:00+00:00"
            }
          ]
        }
        """;

    [Fact]
    public void An_exporter_is_found_by_id_name_or_thumbprint_prefix()
    {
        using var listing = JsonDocument.Parse(Listing);

        Assert.Equal("Archive migration", ExporterSurface.Find(listing.RootElement, "11111111-1111-1111-1111-111111111111").GetProperty("name").GetString());
        Assert.Equal("Documents", ExporterSurface.Find(listing.RootElement, "documents").GetProperty("name").GetString());
        Assert.Equal("Archive migration", ExporterSurface.Find(listing.RootElement, "abcdef01").GetProperty("name").GetString());
        Assert.Equal("revoked 2026-12-22 10:00:00 UTC", ExporterSurface.State(listing.RootElement.GetProperty("sourceExporters")[1]));
        Assert.Equal("active", ExporterSurface.State(listing.RootElement.GetProperty("sourceExporters")[0]));
    }

    [Fact]
    public void An_unknown_exporter_names_the_command_that_lists_them()
    {
        using var listing = JsonDocument.Parse(Listing);

        var thrown = Assert.Throws<CliException>(() => ExporterSurface.Find(listing.RootElement, "nope"));

        Assert.Contains("exporter list", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_private_key_is_refused_before_anything_is_sent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"exporter-{Guid.NewGuid():N}.pem");
        File.WriteAllText(path, "-----BEGIN PRIVATE KEY-----\nMIIE...\n-----END PRIVATE KEY-----\n");
        try
        {
            var thrown = Assert.Throws<CliException>(() => ExporterCertificate.Pem(path));
            Assert.Contains("PRIVATE KEY", thrown.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task PostWithETag_sends_the_tag_and_surfaces_a_stale_one_as_a_reread()
    {
        string? sentIfMatch = null;
        HttpMethod? sentMethod = null;
        var handler = new Recording(request =>
        {
            sentIfMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            sentMethod = request.Method;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"x"}""", Encoding.UTF8, "application/json"),
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var api = new AlcifraApi(http);

        var body = await api.PostWithETagAsync("api/source-exporters/x/revoke", new { reason = "retired" }, "\"tag\"", CancellationToken.None);

        Assert.Equal(HttpMethod.Post, sentMethod);
        Assert.Equal("\"tag\"", sentIfMatch);
        Assert.Equal("x", body.GetProperty("id").GetString());

        var stale = new Recording(_ => new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        using var staleHttp = new HttpClient(stale) { BaseAddress = new Uri("http://localhost/") };
        var thrown = await Assert.ThrowsAsync<CliException>(() =>
            new AlcifraApi(staleHttp).PostWithETagAsync("api/source-exporters/x/revoke", new { }, "\"old\"", CancellationToken.None));
        Assert.Contains("Read it again", thrown.Message, StringComparison.Ordinal);
    }

    private sealed class Recording(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
