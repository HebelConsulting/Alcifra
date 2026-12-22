using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Fetches a version's content from the installation for an offline conflict resolution (ADR 1230 slice 5): the
/// server's current version is the third input of a three-way merge tool. Follows the root's <c>document</c>
/// template, the document's advertised <c>versions</c> rel and the version's <c>download</c> link — never a composed
/// path (ADR 0543). Shared by the desktop and the CLI.
/// </summary>
public static class OfflineServerContent
{
    public static async Task<byte[]> DownloadVersionAsync(
        ApiCore core, Guid documentId, Guid versionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(core);
        var template = await core.RootHrefAsync("document", cancellationToken);
        using var documentResponse = await core.Http.GetAsync(template.Replace("{id}", documentId.ToString()), cancellationToken);
        documentResponse.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await documentResponse.Content.ReadAsStringAsync(cancellationToken));
        var versionsHref = ApiCore.RelHref(document.RootElement, "versions")
            ?? throw new OfflineMergeToolException("The server document advertised no versions rel.");
        var versions = await new VersionsClient(core).GetVersionsAsync(versionsHref, cancellationToken);
        var version = versions.FirstOrDefault(v => v.Id == versionId)
            ?? throw new OfflineMergeToolException("The server version is no longer available.");
        if (version.DownloadUrl is null)
        {
            throw new OfflineMergeToolException("The server version offers no download.");
        }

        using var response = await core.Http.GetAsync(version.DownloadUrl, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }
}
