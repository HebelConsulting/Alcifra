using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// One round of changes to a profile's copy (Mobile #5): the merger over the copy's files and the
/// bookkeeping, changed together and saved together, so they never disagree about what is kept.
/// </summary>
/// <param name="keepSealedPart">Keeps an export's sealed part as it arrived, by its anchor; null removes it.</param>
public sealed class CacheSession(ArchiveMerger merger, CacheState state, Action<byte[]> saveState,
    Action<Guid, byte[]?>? keepSealedPart = null)
{
    public CacheState State => state;

    public ArchiveMerger Merger => merger;

    /// <summary>Applies one kept item, as of <paramref name="at"/> (when it was opened or read).</summary>
    public async Task ApplyAsync(KeptItem item, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        foreach (var id in item.Removed ?? [])
        {
            merger.Remove(id);
            state.Documents.Remove(id);
            if (state.SealedParts.Remove(id))
            {
                keepSealedPart?.Invoke(id, null);
            }
        }

        if (item.Export is { } bytes)
        {
            // Nothing is opened here (core ADR 0931): content envelopes are merged as they arrived, and the export's sealed
            // index data and chat are kept beside the copy as they arrived, opened in memory when the copy opens. Their rows
            // are absent from the export, so the merge removes the subtree's plain ones.
            IArchiveStorage export = new ZipArchiveStorage(bytes);
            var subtree = await merger.MergeAsync(export, cancellationToken);
            KeepSealedPartOf(item, subtree, await SealedExport.SealedPartAsync(export, cancellationToken));
            var versions = await VersionsAsync(export, cancellationToken);
            foreach (var id in subtree)
            {
                // Brought in by a reference (core ADR 0959) and held by nothing else: kept like an opened document,
                // never for the chosen folder whose reference brought it. A refresh of such a document keeps it so;
                // the user opening it makes it an opened one.
                var earlier = state.Documents.GetValueOrDefault(id);
                var byReference = merger.IsByReferenceOnly(id) || (earlier is { ByReference: true } && !(item.Opened && id == item.Anchor));
                if (!versions.TryGetValue(id, out var version))
                {
                    // A folder: kept for a chosen folder it belongs to, so a change beneath it is recognised.
                    if (item.FolderRoot is { } folderRoot && id != folderRoot && !byReference)
                    {
                        state.FolderRoots[id] = folderRoot;
                    }

                    continue;
                }

                var size = version.Blob is { } blob && await export.ReadAsync($"blobs/{blob}", cancellationToken) is { } content ? content.LongLength : 0;
                var opened = !byReference && item.FolderRoot is null && id == item.Anchor;
                state.Documents[id] = new KeptDocument(
                    earlier?.SelfHref,
                    version.Id,
                    version.Blob,
                    size,
                    // Read for a chosen folder is not opened: the last time the user opened it stands.
                    opened ? at : earlier?.LastOpened ?? at,
                    byReference ? null : item.FolderRoot ?? earlier?.FolderRoot,
                    byReference,
                    version.PreviewBytes);
            }

            // What the merge removed (the server no longer has it, or no longer shows it to this user) leaves the books.
            foreach (var gone in state.Documents.Keys.Where(id => !merger.Contains(id)).ToList())
            {
                state.Documents.Remove(gone);
            }
        }

        if (item.Notifications is { } notifications)
        {
            merger.PutNotifications(notifications);
        }
    }

    // The export's sealed part replaces the parts of anchors inside its subtree, which it covers anew.
    private void KeepSealedPartOf(KeptItem item, IReadOnlyCollection<Guid> subtree, byte[]? sealedPart)
    {
        foreach (var covered in state.SealedParts.Keys.Where(a => a != item.Anchor && subtree.Contains(a)).ToList())
        {
            state.SealedParts.Remove(covered);
            keepSealedPart?.Invoke(covered, null);
        }

        if (item.Anchor is not { } anchor)
        {
            return;
        }

        if (sealedPart is not null)
        {
            state.SealedParts[anchor] = new SealedPartEntry(++state.SealedOrder, [.. subtree]);
            keepSealedPart?.Invoke(anchor, sealedPart);
        }
        else if (state.SealedParts.Remove(anchor))
        {
            keepSealedPart?.Invoke(anchor, null);
        }
    }

    /// <summary>Writes the copy and the bookkeeping, and frees content nothing kept refers to any more.</summary>
    public Task SaveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        merger.Flush();
        merger.Prune();
        saveState(state.ToBytes());
        return Task.CompletedTask;
    }

    // The export's kept version per document: its id, its content file (blobRef) and its preview sidecars' bytes
    // (core ADR 1205), so the size limit counts the rendered pages that travel with it.
    private static async Task<Dictionary<Guid, (Guid Id, string? Blob, long PreviewBytes)>> VersionsAsync(IArchiveStorage export, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, (Guid Id, string? Blob, long PreviewBytes)>();
        if (await export.ReadAsync("tree/versions.jsonl", cancellationToken) is not { } bytes)
        {
            return result;
        }

        var previewsByVersion = new Dictionary<Guid, long>();
        if (await export.ReadAsync("tree/previews.jsonl", cancellationToken) is { } previewBytes)
        {
            foreach (var line in Encoding.UTF8.GetString(previewBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var row = JsonDocument.Parse(line);
                var r = row.RootElement;
                if (!r.TryGetProperty("versionId", out var versionId) || !versionId.TryGetGuid(out var vid)
                    || !r.TryGetProperty("blobRef", out var blobRef) || blobRef.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var blob = blobRef.GetString();
                var length = blob is { Length: > 0 } && await export.ReadAsync($"blobs/{blob}", cancellationToken) is { } content ? content.LongLength : 0;
                previewsByVersion[vid] = previewsByVersion.GetValueOrDefault(vid) + length;
            }
        }

        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var row = JsonDocument.Parse(line);
            var r = row.RootElement;
            var versionId = r.GetProperty("id").GetGuid();
            result[r.GetProperty("documentId").GetGuid()] = (versionId,
                r.TryGetProperty("blobRef", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null,
                previewsByVersion.GetValueOrDefault(versionId));
        }

        return result;
    }
}
