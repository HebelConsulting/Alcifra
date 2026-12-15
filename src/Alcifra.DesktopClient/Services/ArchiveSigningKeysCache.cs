using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Keeps each profile's copy of the installation's public <c>.alcifra</c> signing certificates (ADR 0961), refreshed
/// at sign-in from the root's <c>archiveSigningKeys</c> rel. The cache exists for the OPEN: an archive must verify its
/// cover with no server in reach (owner, 2026-12-03), and the profile is where a later offline run reads them from.
/// </summary>
public static class ArchiveSigningKeysCache
{
    /// <summary>Fetches the keys now and remembers them on the profile whose root this is; silent on every failure —
    /// an old server without the rel simply leaves the cache as it was, and the open says why if none is known.</summary>
    public static async Task RefreshAsync(AlcifraApiClient api)
    {
        if (api.IsArchive)
        {
            return;
        }

        try
        {
            var links = await api.GetRootLinksAsync();
            if (links.GetValueOrDefault("archiveSigningKeys") is not { } href)
            {
                return;
            }

            using var response = await api.Core.Http.GetAsync(href);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var pems = json.GetProperty("certificates").EnumerateArray()
                .Select(p => p.GetString() ?? string.Empty)
                .Where(pem => pem.Length > 0)
                .ToList();
            if (pems.Count > 0)
            {
                Remember(api.Core.RootUrl, pems);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            DesktopLog.Warn("The archive signing keys could not be cached: {Reason}", e.Message);
        }
    }

    /// <summary>The profile's cached keys as certificates, newest first; empty when none was ever seen.</summary>
    public static IReadOnlyList<System.Security.Cryptography.X509Certificates.X509Certificate2> For(string apiRootUrl)
    {
        // One installation may be named by several Server records: their cached keys describe the same server,
        // so the set is the union (identical keys collapse to one).
        var servers = ServerProfileStore.Load().Servers.Where(s =>
            string.Equals(s.ApiRootUrl.TrimEnd('/'), apiRootUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        return [.. servers.SelectMany(s => s.ArchiveSigningKeysPem).Distinct()
            .Select(pem => System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem))];
    }

    /// <summary>Every profile's cached keys, one set per profile that has any — what a file association's launch
    /// tries, having no selected server to prefer (it belongs to whichever installation signed the archive).</summary>
    public static IReadOnlyList<IReadOnlyList<System.Security.Cryptography.X509Certificates.X509Certificate2>> AllCached() =>
        [.. ServerProfileStore.Load().Servers
            .Where(s => s.ArchiveSigningKeysPem.Count > 0)
            .Select(s => (IReadOnlyList<System.Security.Cryptography.X509Certificates.X509Certificate2>)
                [.. s.ArchiveSigningKeysPem.Select(pem => System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem))])];

    private static void Remember(string apiRootUrl, IReadOnlyList<string> pems)
    {
        var config = ServerProfileStore.Load();
        var servers = config.Servers.Where(s =>
            string.Equals(s.ApiRootUrl.TrimEnd('/'), apiRootUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)).ToList();
        if (servers.Count == 0)
        {
            return;
        }

        foreach (var server in servers)
        {
            server.ArchiveSigningKeysPem = [.. pems];
        }

        ServerProfileStore.Save(config);
    }
}
