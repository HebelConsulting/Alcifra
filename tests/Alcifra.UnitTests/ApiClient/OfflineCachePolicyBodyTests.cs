using System.Net;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.UnitTests.ApiClient;

// ADR 1160: the phone's one-PIN-per-session policy is the TENANT's own setting on the offline-cache policy. The save
// sends the whole policy, so a PUT without the field would CLEAR what an administrator set — pinned here at the wire.
public sealed class OfflineCachePolicyBodyTests
{
    [Fact]
    public async Task Saving_the_policy_carries_pin_once_per_session_and_reading_parses_it()
    {
        string? body = null;
        var handler = new Handler(request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return """
                {"allowed":true,"notifications":true,"openedDocuments":true,"chosenFolders":true,
                 "unlockMode":"UserChooses","refreshMode":"UserChooses","maxUnlockedMinutes":15,
                 "pinOncePerSession":true,"canEdit":true,
                 "links":[{"rel":"self","href":"/api/offline-cache-policy","method":"GET"}]}
                """;
        });
        var core = ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });
        var policy = new ProfileClient.OfflineCachePolicy(true, true, true, true, "UserChooses", "UserChooses", 15, true,
            "/api/offline-cache-policy", "\"1\"")
        {
            PinOncePerSession = true,
        };

        var saved = await new ProfileClient(core).SaveOfflineCachePolicyAsync(policy);

        Assert.True(saved.PinOncePerSession);   // the answer parses the field
        Assert.True(JsonDocument.Parse(body!).RootElement.GetProperty("pinOncePerSession").GetBoolean());
    }

    [Fact]
    public async Task Write_back_allowed_is_sent_and_absent_reads_as_allowed()
    {
        string? body = null;
        var handler = new Handler(request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return """
                {"allowed":true,"notifications":true,"openedDocuments":true,"chosenFolders":true,
                 "unlockMode":"UserChooses","refreshMode":"UserChooses","maxUnlockedMinutes":15,
                 "pinOncePerSession":false,"canEdit":true,
                 "links":[{"rel":"self","href":"/api/offline-cache-policy","method":"GET"}]}
                """;
        });
        var core = ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });
        var policy = new ProfileClient.OfflineCachePolicy(true, true, true, true, "UserChooses", "UserChooses", 15, true,
            "/api/offline-cache-policy", "\"1\"")
        {
            WriteBackAllowed = false,
        };

        var saved = await new ProfileClient(core).SaveOfflineCachePolicyAsync(policy);

        Assert.False(JsonDocument.Parse(body!).RootElement.GetProperty("writeBackAllowed").GetBoolean());
        Assert.True(saved.WriteBackAllowed);   // an older server that omits the field allows write-back
    }

    private sealed class Handler(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer(request), Encoding.UTF8, "application/json"),
            });
    }
}
