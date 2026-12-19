using System.Net;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.UnitTests.ApiClient;

// #2472: the shared API client reads the caller's outbound-e-mail language from the same "me" read, and sends the
// preference PUT at the advertised rel (never a composed path, ADR 0543).
public sealed class ProfilePreferredLanguageTests
{
    [Fact]
    public async Task The_preferred_language_is_read_from_the_me_resource_and_saved_through_its_rel()
    {
        var sent = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = new Handler(request =>
        {
            var body = request.Content?.ReadAsStringAsync().Result;
            sent.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return request.RequestUri.AbsolutePath switch
            {
                "/api" => (HttpStatusCode.OK, """{"links":[{"rel":"me","href":"/api/me","method":"GET"}]}"""),
                "/api/me" => (HttpStatusCode.OK, """
                    {"preferredLanguage":"de","links":[
                      {"rel":"self","href":"/api/me","method":"GET"},
                      {"rel":"language","href":"/api/me/language","method":"PUT"}]}
                    """),
                "/api/me/language" => (HttpStatusCode.NoContent, string.Empty),
                _ => (HttpStatusCode.NotFound, string.Empty),
            };
        });
        var core = ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });
        var profile = new ProfileClient(core);

        Assert.Equal("de", await profile.MyPreferredLanguageAsync());

        await profile.SetMyPreferredLanguageAsync("fr");
        Assert.Equal("fr", await profile.MyPreferredLanguageAsync());

        var put = Assert.Single(sent, r => r.Method == HttpMethod.Put);
        Assert.Equal("/api/me/language", put.Path);
        Assert.Equal("fr", JsonDocument.Parse(put.Body!).RootElement.GetProperty("language").GetString());
    }

    private sealed class Handler(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = answer(request);
            var content = status == HttpStatusCode.NoContent
                ? null
                : new StringContent(body, Encoding.UTF8, "application/json");
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }
}
