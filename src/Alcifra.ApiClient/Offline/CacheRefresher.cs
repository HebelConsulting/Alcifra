using System.Net;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.ApiClient.Offline;

/// <summary>What one refresh did, for Settings to say.</summary>
public sealed record RefreshResult(int Kept, int Updated, int Removed, bool ChangesOffered);

/// <summary>
/// Brings a profile's copy up to date (Mobile #5; owner decisions 2026-10-13/14), from the server's offline
/// exports (core ADR 0927) merged into the copy: a chosen folder is ONE export of its subtree; "changes since" (core ADR
/// 0925) names what changed, and only those documents are exported again, and a kept folder that changed (a
/// reference placed or removed, core ADR 0959) (a newer version downloaded, or the document
/// removed, as the user chose); a deleted document goes; a new one in a chosen folder comes. Once a day it re-checks
/// that the user may still see what is kept, and it evicts documents brought in by references, then those kept
/// because they were opened, least recently opened first, down to the size limit.
/// </summary>
/// <remarks>
/// Runs inside <see cref="OfflineCache.WithKeyAsync{T}"/>: the bookkeeping is sealed to the security key (owner
/// decision), so a locked copy is not refreshed. Exports obey the network choice; a re-check and removals need no
/// download and always run. Nothing an export carries sealed is opened here (core ADR 0931): it is kept as it arrived.
/// </remarks>
/// <param name="urgentStores">The password stores needing an urgent re-seal, with their entries (#159); null when the
/// stores could not be read. Defaults to asking the server.</param>
public sealed class CacheRefresher(OfflineCache cache, ApiCore core, CacheKeeper keeper, Func<bool> mayDownload,
    Func<CancellationToken, Task<IReadOnlyList<UrgentStore>?>>? urgentStores = null)
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<UrgentStore>?>> _urgentStores =
        urgentStores ?? (cancellationToken => UrgentStores.ReadAsync(core, cancellationToken));

    private readonly ChangesClient _changes = new(core);
    private readonly DocumentsClient _documents = new(core, () => new RemindersClient(core));

    /// <summary>How often kept documents are re-checked for access (permission changes are not "changes").</summary>
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromDays(1);

    public async Task<RefreshResult> RefreshAsync(OfflineChoices choices, CancellationToken cancellationToken = default)
    {
        var session = await cache.OpenSessionAsync(cancellationToken);
        var state = session.State;
        var now = DateTimeOffset.UtcNow;
        var (kept, updated, removed) = (0, 0, 0);
        var offered = await _changes.IsOfferedAsync(cancellationToken);
        var download = mayDownload();

        // The cursor BEFORE the fill: whatever changes while the folders are exported comes through it next time.
        if (offered && state.Cursor is null)
        {
            state.Cursor = await _changes.StartAsync(cancellationToken);
        }

        // Folders no longer chosen: what was kept only for them goes.
        var roots = choices.KeptFolders.ToDictionary(f => f.Id);
        foreach (var gone in state.FilledRoots.Where(r => !roots.ContainsKey(r)).ToList())
        {
            removed += await RemoveAsync(session, [.. state.Documents.Where(d => d.Value.FolderRoot == gone).Select(d => d.Key)
                .Concat(state.FolderRoots.Where(f => f.Value == gone).Select(f => f.Key))]);
            foreach (var folder in state.FolderRoots.Where(f => f.Value == gone).Select(f => f.Key).ToList())
            {
                state.FolderRoots.Remove(folder);
            }

            state.FilledRoots.Remove(gone);
        }

        // Everything this refresh exports is fetched first, then merged in order; sealed parts stay sealed (core ADR 0931).
        var fetched = new List<(KeptItem Item, Fetched Why)>();
        if (download)
        {
            foreach (var root in roots.Values.Where(r => !state.FilledRoots.Contains(r.Id)))
            {
                // One export of the whole subtree. One folder the server refuses does not cost the rest of the refresh.
                try
                {
                    if (await ExportAsync(root.Id, root.Id, cancellationToken) is { } item)
                    {
                        fetched.Add((item, Fetched.Root));
                    }
                }
                catch (HttpRequestException e) when (e.StatusCode is not null)
                {
                    ApiClientSettings.Logger.LogWarning(e, "A chosen folder could not be kept offline ({Status}); the rest of the copy is refreshed", e.StatusCode);
                }
            }
        }

        string? nextCursor = null;
        if (offered && state.Cursor is { } cursor)
        {
            var page = await _changes.SinceAsync(cursor, cancellationToken);
            foreach (var change in page.Changes)
            {
                switch (await DecideAsync(session, change, choices, roots, download, cancellationToken))
                {
                    case ({ } item, var why):
                        fetched.Add((item, why));
                        break;
                    case (null, Fetched.Removed):
                        removed++;
                        break;
                }
            }

            nextCursor = page.Cursor;
        }

        var opened = fetched.Select(f => f.Item).ToList();
        for (var i = 0; i < opened.Count; i++)
        {
            var before = state.Documents.Count;
            await session.ApplyAsync(opened[i], now, cancellationToken);
            switch (fetched[i].Why)
            {
                case Fetched.Root:
                    kept += Math.Max(0, state.Documents.Count - before);
                    state.FilledRoots.Add(opened[i].Anchor!.Value);
                    break;
                case Fetched.Added:
                    kept++;
                    break;
                case Fetched.Newer:
                    updated++;
                    break;
            }
        }

        if (nextCursor is not null)
        {
            state.Cursor = nextCursor;
        }

        if (state.LastRecheck is not { } last || now - last > RecheckEvery)
        {
            removed += await RecheckAsync(session, cancellationToken);
            state.LastRecheck = now;
        }

        // After the changes, so an entry the feed brought again in this refresh goes too (#159).
        if (await _urgentStores(cancellationToken) is { } urgent)
        {
            removed += await DropUrgentAsync(session, urgent, cancellationToken);
        }

        removed += await EvictAsync(session, choices.SizeLimitMegabytes, cancellationToken);
        await session.SaveAsync(cancellationToken);
        return new RefreshResult(kept, updated, removed, offered);
    }

    // Why an export was fetched, for the counts Settings shows; Removed: nothing to fetch, the document went.
    private enum Fetched { Root, Added, Newer, Details, Removed, Nothing }

    // What one change asks of the copy: a removal is done at once (it needs no card); an export is fetched and returned
    // for the update to open and merge with the rest.
    private async Task<(KeptItem? Item, Fetched Why)> DecideAsync(CacheSession session, ChangesClient.Change change, OfflineChoices choices,
        IReadOnlyDictionary<Guid, ChosenFolder> roots, bool download, CancellationToken cancellationToken)
    {
        var state = session.State;
        Guid? rootOfParent = change.ParentId is { } p
            ? roots.ContainsKey(p) ? p : state.FolderRoots.TryGetValue(p, out var r) ? r : null
            : null;

        if (change.Deleted)
        {
            var held = state.Documents.ContainsKey(change.Id) || state.FolderRoots.Remove(change.Id) || session.Merger.Contains(change.Id);
            return held && await RemoveAsync(session, [change.Id]) > 0 ? (null, Fetched.Removed) : (null, Fetched.Nothing);
        }

        if (state.Documents.TryGetValue(change.Id, out var known))
        {
            var newer = change.CurrentVersionId != known.VersionId;
            if (newer && !choices.KeepUpdated)
            {
                await RemoveAsync(session, [change.Id]);   // "remove when newer": gone for good
                return (null, Fetched.Removed);
            }

            // A newer version, or new details (name, place, index data, chat): exported again when downloads may run.
            return download && await ExportAsync(change.Id, known.FolderRoot, cancellationToken) is { } item
                ? (item, newer ? Fetched.Newer : Fetched.Details)
                : (null, Fetched.Nothing);
        }

        // A kept folder changed: renamed, or a reference placed into it or removed from it (core ADR 0959, the folder is
        // stamped). Exported again, so a reference's document arrives in the copy, or leaves it.
        if (ChangedKeptFolder(change, roots, state) is { } keptRoot)
        {
            return download && await ExportAsync(change.Id, keptRoot, cancellationToken) is { } again ? (again, Fetched.Details) : (null, Fetched.Nothing);
        }

        // New in a chosen folder, a document or a folder (with whatever it already holds): one export.
        return rootOfParent is { } root && !state.FolderRoots.ContainsKey(change.Id) && download
            && await ExportAsync(change.Id, root, cancellationToken) is { } added
            ? (added, change.IsFolder ? Fetched.Details : Fetched.Added)
            : (null, Fetched.Nothing);
    }

    /// <summary>
    /// The chosen folder a changed folder is kept for, when it is a chosen folder already filled, or a folder kept
    /// beneath one; null otherwise (a new folder, or one not kept).
    /// </summary>
    public static Guid? ChangedKeptFolder(ChangesClient.Change change, IReadOnlyDictionary<Guid, ChosenFolder> roots, CacheState state) =>
        !change.IsFolder || change.Deleted ? null
        : roots.ContainsKey(change.Id) ? state.FilledRoots.Contains(change.Id) ? change.Id : null
        : state.FolderRoots.TryGetValue(change.Id, out var root) && state.FilledRoots.Contains(root) ? root
        : null;

    // A document or folder's offline export, reached through the root's "document" template (following an advertised
    // link, not composing one, core ADR 0543); null when it is gone, not visible, or not offered.
    private async Task<KeptItem?> ExportAsync(Guid id, Guid? folderRoot, CancellationToken cancellationToken) =>
        await DocumentLinksAsync(id, cancellationToken) is { } links ? await keeper.ExportAsync(id, links, folderRoot, cancellationToken) : null;

    private async Task<LinkMap?> DocumentLinksAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            return await _documents.GetDocumentLinksAsync(await DocumentHrefAsync(id, cancellationToken), cancellationToken);
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }
    }

    private async Task<string> DocumentHrefAsync(Guid id, CancellationToken cancellationToken) =>
        (await core.RootHrefAsync("document", cancellationToken)).Replace("{id}", id.ToString(), StringComparison.Ordinal);

    // Permission changes are not stamped (core ADR 0925): once a day, every kept document is asked for again, cheaply,
    // and what the user may no longer see goes.
    private async Task<int> RecheckAsync(CacheSession session, CancellationToken cancellationToken)
    {
        var gone = new List<Guid>();
        foreach (var id in session.State.Documents.Keys)
        {
            // Only an explicit "not yours any more" drops a document; any other answer leaves it for the next check.
            using var response = await core.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, await DocumentHrefAsync(id, cancellationToken)),
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                gone.Add(id);
            }
        }

        if (gone.Count > 0)
        {
            ApiClientSettings.Logger.LogInformation("The offline copy dropped {Count} documents the user may no longer see", gone.Count);
        }

        return await RemoveAsync(session, gone, cancellationToken);
    }

    // Until the kept content fits: first what references brought in, then opened documents, each least recently opened
    // first (core ADR 0959); a chosen folder's never.
    /// <summary>
    /// Drops every kept entry of a store that needs an urgent re-seal (#159, owner 2026-11-02): a key that could read it
    /// was revoked, and the copies here are sealed to that key too. The store is remembered for the offline list, and
    /// forgotten once it is no longer urgent; its entries come back when opened again or exported with a chosen folder.
    /// </summary>
    /// <param name="urgent">Every store that is urgent NOW: one missing from it is no longer.</param>
    public static async Task<int> DropUrgentAsync(CacheSession session, IReadOnlyList<UrgentStore> urgent, CancellationToken cancellationToken = default)
    {
        var state = session.State;
        foreach (var gone in state.DroppedStores.Keys.Where(id => urgent.All(u => u.Id != id)).ToList())
        {
            state.DroppedStores.Remove(gone);
        }

        var removed = 0;
        foreach (var store in urgent)
        {
            var kept = store.Entries.Where(state.Documents.ContainsKey).ToList();
            if (kept.Count == 0)
            {
                continue;
            }

            removed += await RemoveAsync(session, kept, cancellationToken);
            state.DroppedStores[store.Id] = store.Name;
            ApiClientSettings.Logger.LogInformation(
                "The offline copy dropped {Count} entr(ies) of the password store {Store}: a key that could read it was revoked", kept.Count, store.Id);
        }

        return removed;
    }

    public static async Task<int> EvictAsync(CacheSession session, int limitMegabytes, CancellationToken cancellationToken = default)
    {
        if (limitMegabytes <= 0)
        {
            return 0;
        }

        var limit = limitMegabytes * 1024L * 1024L;
        var used = session.State.Documents.Values.Where(d => d.Blob is not null).DistinctBy(d => d.Blob).Sum(d => d.Bytes)
            + session.State.Documents.Values.Sum(d => d.PreviewsBytes);
        var evicted = new List<Guid>();
        foreach (var (id, document) in session.State.Documents.Where(d => !d.Value.FromFolder)
            .OrderBy(d => d.Value.ByReference ? 0 : 1).ThenBy(d => d.Value.LastOpened))
        {
            if (used <= limit)
            {
                break;
            }

            evicted.Add(id);
            if (document.Blob is { } blob && !session.State.Documents.Any(d => d.Key != id && !evicted.Contains(d.Key) && d.Value.Blob == blob))
            {
                used -= document.Bytes;
            }

            used -= document.PreviewsBytes;
        }

        return await RemoveAsync(session, evicted, cancellationToken);
    }

    private static async Task<int> RemoveAsync(CacheSession session, IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count > 0)
        {
            await session.ApplyAsync(new KeptItem(Removed: ids), DateTimeOffset.UtcNow, cancellationToken);
        }

        return ids.Count;
    }
}
