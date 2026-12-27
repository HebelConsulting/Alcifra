using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The desktop profile's lazy-cache keeping (ADR 1254): the per-profile choices clamped by the tenant's policy drive
/// automatic keeping of opened documents and chosen folders, the size limit, and the bookkeeping pass. Each kept item
/// is a sealed <see cref="OfflineLazyCache"/> under the shared root; Work offline remains the explicit per-folder
/// action over its anchor.
/// </summary>
public static class DesktopOfflineCache
{
    private static readonly object Gate = new();
    private static readonly List<OfflineLazyCache> Active = [];

    /// <summary>The bookkeeping policy for a profile's effective choices: its size limit, no age expiry.</summary>
    public static OfflineLazyCachePolicy PolicyFor(OfflineChoices effective) => new()
    {
        MaxTotalBytes = effective.SizeLimitMegabytes <= 0 ? 0 : effective.SizeLimitMegabytes * 1024L * 1024L,
        MaxAge = null,
    };

    public static OfflineChoices Effective(Guid profileId, ProfileClient.OfflineCachePolicy? policy) =>
        DesktopOfflineChoicesStore.For(profileId).Within(policy);

    /// <summary>Reads the tenant's offline-cache policy; null where the installation does not offer it.</summary>
    public static async Task<ProfileClient.OfflineCachePolicy?> PolicyAsync(AlcifraApiClient api, CancellationToken cancellationToken = default)
    {
        try
        {
            return await api.Profile.GetOfflineCachePolicyAsync(cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Keeps a document the user just opened, when the profile's effective choices keep opened documents.</summary>
    public static async Task<bool> KeepOpenedDocumentAsync(
        AlcifraApiClient api, Guid profileId, string callerEmail, Guid documentId, string documentName, LinkMap? links,
        ProfileClient.OfflineCachePolicy? policy, CancellationToken cancellationToken = default)
    {
        var effective = Effective(profileId, policy);
        if (!effective.Enabled || !effective.OpenedDocuments)
        {
            return false;
        }

        var selfHref = links?.Href("self") ?? links?.Href("document");
        var exportHref = links?.Href("offlineExport");
        if (exportHref is null && selfHref is { Length: > 0 })
        {
            exportHref = (await api.Documents.GetDocumentLinksAsync(selfHref, cancellationToken)).Href("offlineExport");
        }

        if (exportHref is null)
        {
            return false;
        }

        await FillAsync(api, documentId, documentName, callerEmail, exportHref, PolicyFor(effective),
            OfflineLazyCacheOrigin.OpenedDocument, cancellationToken);
        return true;
    }

    /// <summary>Keeps one chosen folder's subtree as a protected chosen-folder cache.</summary>
    public static async Task<bool> KeepChosenFolderAsync(
        AlcifraApiClient api, Guid profileId, string callerEmail, ChosenFolder folder,
        ProfileClient.OfflineCachePolicy? policy, CancellationToken cancellationToken = default)
    {
        var effective = Effective(profileId, policy);
        if (!effective.Enabled || !effective.ChosenFolders)
        {
            return false;
        }

        var links = await api.Documents.GetDocumentLinksAsync(folder.Href, cancellationToken);
        if (links.Href("offlineExport") is not { } exportHref)
        {
            return false;
        }

        await FillAsync(api, folder.Id, folder.Name, callerEmail, exportHref, PolicyFor(effective),
            OfflineLazyCacheOrigin.ChosenFolder, cancellationToken);
        return true;
    }

    /// <summary>Keeps every chosen folder (the settings' Update now, and a folder newly chosen).</summary>
    public static async Task<int> KeepChosenFoldersAsync(
        AlcifraApiClient api, Guid profileId, string callerEmail, ProfileClient.OfflineCachePolicy? policy,
        CancellationToken cancellationToken = default)
    {
        var effective = Effective(profileId, policy);
        if (!effective.Enabled || !effective.ChosenFolders)
        {
            return 0;
        }

        var kept = 0;
        foreach (var folder in effective.KeptFolders)
        {
            try
            {
                if (await KeepChosenFolderAsync(api, profileId, callerEmail, folder, policy, cancellationToken))
                {
                    kept++;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException)
            {
                DesktopLog.Warn(e, "Could not keep chosen folder {Folder} offline", folder.Name);
            }
        }

        return kept;
    }

    /// <summary>Applies the profile's effective size limit to the kept caches.</summary>
    public static async Task<OfflineLazyCacheReport> BookkeepAsync(
        Guid profileId, ProfileClient.OfflineCachePolicy? policy, CancellationToken cancellationToken = default)
    {
        var effective = Effective(profileId, policy);
        return await LazyCacheStores.BookkeepAsync(PolicyFor(effective), cancellationToken: cancellationToken);
    }

    /// <summary>How many bytes this profile's caches hold on this device.</summary>
    public static long HeldBytes(AlcifraApiClient api, string callerEmail) =>
        LazyCacheStores.Inspect()
            .Where(info => info.IsIntact && info.Identity is { } identity
                && string.Equals(identity.CallerEmail, callerEmail, StringComparison.OrdinalIgnoreCase)
                && string.Equals(identity.ApiRoot.TrimEnd('/'), api.Core.RootUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            .Sum(info => info.SizeBytes);

    /// <summary>Deletes every cache this profile kept on this device.</summary>
    public static int DeleteLocalCopies(AlcifraApiClient api, string callerEmail)
    {
        var removed = 0;
        foreach (var info in LazyCacheStores.Inspect())
        {
            if (info.Identity is not { } identity
                || !string.Equals(identity.CallerEmail, callerEmail, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(identity.ApiRoot.TrimEnd('/'), api.Core.RootUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (Directory.Exists(info.Directory))
                {
                    Directory.Delete(info.Directory, recursive: true);
                    removed++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                DesktopLog.Warn(e, "Could not delete offline cache {Directory}", info.Directory);
            }
        }

        return removed;
    }

    /// <summary>
    /// ADR 1270 §1: adds a preview generated on this device to every kept copy this person has on this machine
    /// that holds the version. A copy whose key needs a card is skipped here (no PIN prompt for a background
    /// write) and gets its preview when the copy is opened; a written preview is sealed inside a sealed copy.
    /// </summary>
    public static async Task<int> StoreGeneratedPreviewAsync(
        AlcifraApiClient api, string callerEmail, PreviewGeneration generation, CancellationToken cancellationToken = default)
    {
        var stored = 0;
        foreach (var identity in LazyCacheStores.List())
        {
            if (!string.Equals(identity.CallerEmail, callerEmail, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(identity.ApiRoot.TrimEnd('/'), api.Core.RootUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cache = await LazyCacheStores.TryOpenExistingQuietAsync(identity, cancellationToken);
            if (cache is null)
            {
                continue;
            }

            try
            {
                var snapshot = await cache.OpenSnapshotAsync(cancellationToken);
                var holdsVersion = snapshot.AllDocuments()
                    .Any(d => snapshot.Versions(d.Id).Any(v => v.Id == generation.VersionId));
                if (!holdsVersion)
                {
                    continue;
                }

                if (await cache.StoreGeneratedPreviewAsync(generation.VersionId, generation.Source,
                        generation.Content, generation.FileExtension, generation.ContentType, cancellationToken) is not null)
                {
                    stored++;
                }
            }
            finally
            {
                cache.Dispose();
            }
        }

        return stored;
    }

    /// <summary>Registers an opened cache so the settings' Lock action can lock it.</summary>
    public static void Track(OfflineLazyCache cache)
    {
        lock (Gate)
        {
            if (!Active.Contains(cache))
            {
                Active.Add(cache);
            }
        }
    }

    /// <summary>Locks every cache opened in this session: drops its in-memory key (ADR 1254).</summary>
    public static int LockAll()
    {
        List<OfflineLazyCache> open;
        lock (Gate)
        {
            open = [.. Active];
            Active.Clear();
        }

        foreach (var cache in open)
        {
            cache.Dispose();
        }

        return open.Count;
    }

    private static async Task FillAsync(
        AlcifraApiClient api, Guid anchorId, string anchorName, string callerEmail, string exportHref,
        OfflineLazyCachePolicy policy, OfflineLazyCacheOrigin origin, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Path.GetTempPath(), $"alcifra-offline-{Guid.NewGuid():N}.zip");
        try
        {
            using (var response = await api.Core.Http.GetAsync(exportHref, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(temporary);
                await response.Content.CopyToAsync(file, cancellationToken);
            }

            var fill = await LazyCacheStores.OpenOrCreateForProfileAsync(
                LazyCacheStores.RootDirectory, api.Core, anchorId, anchorName, callerEmail,
                new ZipFileArchiveStorage(temporary), policy, origin, cancellationToken);
            fill.Cache.Dispose();
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
