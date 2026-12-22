using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.Cli.Commands;
using Microsoft.Extensions.Logging;

namespace Alcifra.Cli.Infrastructure;

/// <summary>
/// The CLI's trust root for opening a sealed <c>.alcifra</c> offline (ADR 0961, ADR 1246): the installation's public
/// archive-signing certificates, fetched from the root's advertised <c>archiveSigningKeys</c> rel while signed in and
/// cached by API root so a later run on the road verifies covers with no server in reach. Explicit
/// <c>--signing-key</c> files are trusted for that one open without being cached.
/// </summary>
public static class CliArchiveTrust
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The cached certificates for <paramref name="apiRoot"/>, newest-known order as saved; empty when none.</summary>
    public static IReadOnlyList<X509Certificate2> LoadKeys(string apiRoot)
    {
        ArgumentNullException.ThrowIfNull(apiRoot);
        var pems = ReadCache().GetValueOrDefault(Normalize(apiRoot)) ?? [];
        var certificates = new List<X509Certificate2>();
        foreach (var pem in pems)
        {
            try
            {
                certificates.Add(X509Certificate2.CreateFromPem(pem));
            }
            catch (CryptographicException)
            {
                // One unreadable cached entry does not discard the installation's other keys.
            }
        }

        return certificates;
    }

    /// <summary>Remembers the installation's signing certificates for a later offline open.</summary>
    public static void Remember(string apiRoot, IReadOnlyList<string> pems)
    {
        ArgumentNullException.ThrowIfNull(apiRoot);
        var cache = ReadCache();
        cache[Normalize(apiRoot)] = [.. pems.Where(pem => !string.IsNullOrWhiteSpace(pem))];
        WriteCache(cache);
    }

    /// <summary>
    /// Fetches the root's <c>archiveSigningKeys</c> rel and remembers the certificates. Returns false when the root
    /// advertises no such rel or the request fails; never throws for a transient failure (a caller on the road still
    /// uses whatever is cached).
    /// </summary>
    public static async Task<bool> RefreshAsync(ApiCore core, string apiRoot, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(core);
        try
        {
            var links = await core.GetRootLinksAsync(cancellationToken);
            if (!links.TryGetValue("archiveSigningKeys", out var href))
            {
                logger.LogDebug("The installation advertises no archiveSigningKeys rel; keeping the cached signing keys.");
                return false;
            }

            using var response = await core.Http.GetAsync(href, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("The archive signing keys answered {Status}; keeping the cached keys.", (int)response.StatusCode);
                return false;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("certificates", out var certificates) || certificates.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var pems = certificates.EnumerateArray()
                .Select(entry => entry.GetString())
                .Where(pem => !string.IsNullOrWhiteSpace(pem))
                .Select(pem => pem!)
                .ToList();
            if (pems.Count == 0)
            {
                return false;
            }

            Remember(apiRoot, pems);
            logger.LogDebug("Cached {Count} archive signing key(s) for {ApiRoot}.", pems.Count, apiRoot);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException
            or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("The archive signing keys could not be refreshed: {Reason}", e.Message);
            return false;
        }
    }

    /// <summary>Loads public signing certificates from <c>--signing-key</c> files (PEM or DER), refusing an empty read.</summary>
    public static IReadOnlyList<X509Certificate2> LoadSigningKeyFiles(IEnumerable<string> paths)
    {
        var keys = new List<X509Certificate2>();
        foreach (var path in paths)
        {
            var loaded = InspectSurface.LoadCertificates(path);
            if (loaded.Count == 0)
            {
                throw new CliException($"No certificate was found in --signing-key '{path}'. Name a PEM or DER public certificate.");
            }

            keys.AddRange(loaded);
        }

        return keys;
    }

    /// <summary>The distinct certificates by public key, preserving order.</summary>
    public static IReadOnlyList<X509Certificate2> Distinct(IEnumerable<X509Certificate2> certificates)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<X509Certificate2>();
        foreach (var certificate in certificates)
        {
            var key = Convert.ToHexString(certificate.PublicKey.ExportSubjectPublicKeyInfo());
            if (seen.Add(key))
            {
                result.Add(certificate);
            }
        }

        return result;
    }

    private static string Normalize(string apiRoot) => apiRoot.TrimEnd('/').ToLowerInvariant();

    private static Dictionary<string, List<string>> ReadCache()
    {
        var path = CliOfflinePaths.ArchiveSigningKeysFile;
        if (!File.Exists(path))
        {
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(path), Json)
                ?? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void WriteCache(Dictionary<string, List<string>> cache)
    {
        var path = CliOfflinePaths.ArchiveSigningKeysFile;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(cache, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ApiClientSettings.Logger.LogWarning("The archive signing key cache could not be saved: {Reason}", e.Message);
        }
    }
}
