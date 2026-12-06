using System.Net;
using System.Net.Http.Json;

namespace Alcifra.EndToEndTests;

// The installation's platform-wide settings (ADR 1133, #2615) and the surfaces #2619 added around the phone push server:
// the platform administrator's write contract (If-Match 428/412, ETag out), the root rel that makes the surface
// reachable, and the precedence a tenant sees — its own override, else the platform default, else the deployment config.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class PlatformSettingsTests
{
    private const string Self = "/api/platform-settings";
    private const string PushServer = "/api/platform-settings/push-server";

    private readonly E2EApiFactory _factory;

    public PlatformSettingsTests(E2EApiFactory factory) => _factory = factory;

    private async Task<HttpClient> PlatformAdminAsync()
    {
        var (clientId, secret) = await _factory.SeedPlatformAdministratorAsync();
        return _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
    }

    private async Task<HttpClient> TenantAdminAsync(Guid tenantId)
    {
        var email = $"ps-admin-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, email, "ps-1234", "Push Admin");
        await _factory.GrantTenantAdminAsync(email);
        return _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "ps-1234"));
    }

    // A PUT carrying an If-Match (or none, when etag is null), so the precondition contract is exercised as a client meets it.
    private static async Task<HttpResponseMessage> PutPushServerAsync(HttpClient client, string? value, string? etag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, PushServer)
        {
            Content = JsonContent.Create(new { value }),
        };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    public async Task The_platform_push_server_is_a_platform_administrator_surface_with_an_If_Match_contract()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var platform = await PlatformAdminAsync();
        using var tenantAdmin = await TenantAdminAsync(tenantId);

        // A tenant administrator cannot read it, and its own root advertises no way to it (ADR 0206: a different
        // principal kind — emitting the rel to a tenant user would hand them an address that can only answer 403).
        Assert.Equal(HttpStatusCode.Forbidden, (await tenantAdmin.GetAsync(Self)).StatusCode);
        var tenantRoot = await TestJson.Get(tenantAdmin, "/api");
        Assert.DoesNotContain("platformSettings", tenantRoot.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()));

        // The platform administrator's root carries the rel; following it reads the settings.
        var platformRoot = await TestJson.Get(platform, "/api");
        Assert.Contains("platformSettings", platformRoot.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()));
        var read = await TestJson.Get(platform, Self);
        Assert.True(read.TryGetProperty("pushServer", out var existing));
        Assert.Contains("push-server", read.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()));

        // Start from unset whatever a previous run left, so the contract below is deterministic.
        if (existing.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            var etag = read.GetProperty("pushServerETag").GetString();
            (await PutPushServerAsync(platform, string.Empty, etag)).EnsureSuccessStatusCode();
            read = await TestJson.Get(platform, Self);
        }

        // The first set needs no precondition and answers the new row's tag.
        using (var firstSet = await PutPushServerAsync(platform, "https://push.platform.ch", etag: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, firstSet.StatusCode);
        }

        read = await TestJson.Get(platform, Self);
        Assert.Equal("https://push.platform.ch", read.GetProperty("pushServer").GetString());
        var current = read.GetProperty("pushServerETag").GetString();
        Assert.False(string.IsNullOrEmpty(current));

        // Changing an existing value is concurrency-tracked like every editable row (ADR 0878): none → 428, stale → 412.
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await PutPushServerAsync(platform, "https://push2.platform.ch", etag: null)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutPushServerAsync(platform, "https://push2.platform.ch", etag: "\"00000000-0000-0000-0000-000000000000\"")).StatusCode);

        // An address a phone could not reach is refused at the write (one code, shared with the tenant override).
        using (var invalid = await PutPushServerAsync(platform, "push.platform.ch", etag: current))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("PUSH_SERVER_INVALID_ADDRESS", (await invalid.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("errorCode").GetString());
        }

        using (var updated = await PutPushServerAsync(platform, "https://push2.platform.ch", etag: current))
        {
            Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        }

        // The precedence a TENANT sees (#2619): the platform default answers while the tenant has no override of its
        // own; the tenant's override wins over it; clearing the override returns the platform's answer; clearing both
        // leaves the deployment config (none here) — which the tenant resource reports as null.
        var tenantSettings = await TestJson.Get(tenantAdmin, "/api/tenant-settings");
        Assert.Equal("https://push2.platform.ch", tenantSettings.GetProperty("effectivePushServer").GetString());

        tenantSettings = await TestJson.Put(tenantAdmin, "/api/tenant-settings/push-server", new { pushServer = "https://push.kristall.ch" });
        Assert.Equal("https://push.kristall.ch", tenantSettings.GetProperty("effectivePushServer").GetString());

        tenantSettings = await TestJson.Put(tenantAdmin, "/api/tenant-settings/push-server", new { pushServer = "" });
        Assert.Equal("https://push2.platform.ch", tenantSettings.GetProperty("effectivePushServer").GetString());

        // Restore: the installation runs other tests, and the demo tenant must not be left with a push server nobody chose.
        read = await TestJson.Get(platform, Self);
        using (var cleared = await PutPushServerAsync(platform, string.Empty, read.GetProperty("pushServerETag").GetString()))
        {
            Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        }

        read = await TestJson.Get(platform, Self);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, read.GetProperty("pushServer").ValueKind);
        tenantSettings = await TestJson.Get(tenantAdmin, "/api/tenant-settings");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, tenantSettings.GetProperty("effectivePushServer").ValueKind);
    }

    // The `alcifra` surfaces (#2619) follow the rels rather than composing addresses (ADR 0543): the root's
    // tenantSettings/platformSettings rels, then the group's settings-push-server/push-server rels — the same writes
    // the commands perform, against a live installation.
    [Fact]
    public async Task The_alcifra_surfaces_follow_the_advertised_rels()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var tenantAdmin = await TenantAdminAsync(tenantId);
        var (platformId, platformSecret) = await _factory.SeedPlatformAdministratorAsync();
        using var platformClient = _factory.CreateAuthedClient(await _factory.GetTokenAsync(platformId, platformSecret));

        var tenantApi = new Alcifra.Cli.Infrastructure.AlcifraApi(tenantAdmin);
        var written = await Alcifra.Cli.Commands.PushServerSurface.WriteAsync(tenantApi, "https://push.kristall.ch", CancellationToken.None);
        Assert.Equal("https://push.kristall.ch", written.GetProperty("pushServer").GetString());
        var (read, _) = await Alcifra.Cli.Commands.PushServerSurface.ReadAsync(tenantApi, CancellationToken.None);
        Assert.Contains("this tenant's own", Alcifra.Cli.Commands.PushServerSurface.Describe(read));

        var platformApi = new Alcifra.Cli.Infrastructure.AlcifraApi(platformClient);
        await Alcifra.Cli.Commands.PlatformPushServerSurface.WriteAsync(platformApi, "https://push.platform.ch", CancellationToken.None);
        var platformRead = await Alcifra.Cli.Commands.PlatformPushServerSurface.ReadResourceAsync(platformApi, CancellationToken.None);
        Assert.Equal("https://push.platform.ch", platformRead.GetProperty("pushServer").GetString());

        // Restore both, so the shared installation is left as found (ADR 0884).
        await Alcifra.Cli.Commands.PlatformPushServerSurface.WriteAsync(platformApi, null, CancellationToken.None);
        await Alcifra.Cli.Commands.PushServerSurface.WriteAsync(tenantApi, null, CancellationToken.None);
    }
}
