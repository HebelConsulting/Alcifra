using System.Net;

namespace Alcifra.EndToEndTests;

// The metadata cache diagnostics endpoint (2026-12-28 benchmark measures): a platform administrator's read of
// the per-kind counters, reachable from the root rel; tenant callers cannot see the rel or read the address.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class MetadataCacheDiagnosticsTests
{
    private const string Self = "/api/diagnostics/metadata-cache";

    private readonly E2EApiFactory _factory;

    public MetadataCacheDiagnosticsTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Only_a_platform_administrator_can_read_the_metadata_cache_counters()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        var (clientId, secret) = await _factory.SeedPlatformAdministratorAsync();
        using var platform = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var email = $"mc-admin-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, email, "mc-1234", "Cache Admin");
        await _factory.GrantTenantAdminAsync(email);
        using var tenantAdmin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "mc-1234"));

        Assert.Equal(HttpStatusCode.Forbidden, (await tenantAdmin.GetAsync(Self)).StatusCode);
        var tenantRoot = await TestJson.Get(tenantAdmin, "/api");
        Assert.DoesNotContain("metadataCache", tenantRoot.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()));

        var platformRoot = await TestJson.Get(platform, "/api");
        Assert.Contains("metadataCache", platformRoot.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()));

        var read = await TestJson.Get(platform, Self);
        Assert.True(read.TryGetProperty("capturedAt", out _));
        Assert.True(read.TryGetProperty("kinds", out var kinds));
        Assert.Equal(System.Text.Json.JsonValueKind.Array, kinds.ValueKind);
        Assert.Contains("self", read.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()));

        using var head = await platform.SendAsync(new HttpRequestMessage(HttpMethod.Head, Self));
        Assert.Equal(HttpStatusCode.NoContent, head.StatusCode);
    }
}
