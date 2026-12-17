using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Alcifra.Client.Services;

/// <summary>One bookmark file as the web Bookmarks tab lists it (#2081, ADR 1062).</summary>
public sealed class WebBookmarkFile
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string FolderName { get; set; } = string.Empty;

    public bool IsPersonal { get; set; }

    public bool CanEdit { get; set; }

    public bool HasContent { get; set; }

    public List<WebBookmarkLink> Links { get; set; } = [];

    public string? Href(string rel) =>
        Links.FirstOrDefault(l => string.Equals(l.Rel, rel, StringComparison.Ordinal))?.Href;
}

public sealed class WebBookmarkLink
{
    public string Rel { get; set; } = string.Empty;

    public string Href { get; set; } = string.Empty;
}

/// <summary>
/// The web Bookmarks tab's reads (#2081), the web twin of the desktop view (#2080, ADR 0511): the caller's
/// bookmark files through the <c>bookmarks</c> root rel, and a file's HTML through its own version's
/// <c>download</c> rel. Nothing is composed; the server's links carry every address.
/// </summary>
public sealed class BookmarksService(HttpClient http, ApiRoot apiRoot)
{
    /// <summary>The files the caller may read, making the personal one on first use as the desktop does.</summary>
    public async Task<IReadOnlyList<WebBookmarkFile>> ListAsync(CancellationToken cancellationToken = default)
    {
        var href = await apiRoot.HrefAsync("bookmarks", cancellationToken);
        if (href is null)
        {
            return [];
        }

        var files = await ReadFilesAsync(href, cancellationToken);
        if (files.Any(f => f.IsPersonal))
        {
            return files;
        }

        using var created = await http.PostAsync(href, null, cancellationToken);
        if (!created.IsSuccessStatusCode && created.StatusCode != HttpStatusCode.Forbidden)
        {
            created.EnsureSuccessStatusCode();
        }

        return await ReadFilesAsync(href, cancellationToken);
    }

    /// <summary>The file's bookmark HTML through its current version's advertised download address.</summary>
    public async Task<string> ReadHtmlAsync(WebBookmarkFile file, CancellationToken cancellationToken = default)
    {
        var versionHref = file.Href("currentVersion")
            ?? throw new InvalidOperationException($"'{file.Name}' has no content this reader may fetch (no 'currentVersion' rel, ADR 0543).");
        using var versionResponse = await http.GetAsync(versionHref, cancellationToken);
        versionResponse.EnsureSuccessStatusCode();
        using var version = JsonDocument.Parse(await versionResponse.Content.ReadAsStringAsync(cancellationToken));
        var download = version.RootElement.GetProperty("links").EnumerateArray()
            .Where(l => string.Equals(l.TryGetProperty("rel", out var rel) ? rel.GetString() : null, "download", StringComparison.Ordinal))
            .Select(l => l.TryGetProperty("href", out var h) ? h.GetString() : null)
            .FirstOrDefault(h => !string.IsNullOrEmpty(h))
            ?? throw new InvalidOperationException($"'{file.Name}' has no download address (ADR 0543).");
        var bytes = await http.GetByteArrayAsync(download, cancellationToken);
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<IReadOnlyList<WebBookmarkFile>> ReadFilesAsync(string href, CancellationToken cancellationToken) =>
        await http.GetFromJsonAsync<List<WebBookmarkFile>>(href, cancellationToken) ?? [];

    /// <summary>Only web addresses open in a browser; a script address from a shared file or a bookmarklet is refused.</summary>
    public static bool IsWebAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
