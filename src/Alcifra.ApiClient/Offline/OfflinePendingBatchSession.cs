using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>The outcome of applying a staged pending batch on this device.</summary>
/// <param name="Rows">The remaining change list after the apply attempt.</param>
/// <param name="Run">The sync run when entries were submitted; null when there was nothing left to submit.</param>
/// <param name="Completed">True when every entry applied and the server pending batch was discarded.</param>
public sealed record OfflinePendingBatchApplyResult(OfflineChangeList Rows, OfflineSyncRunResult? Run, bool Completed);

/// <summary>
/// Works on a server-staged pending batch from another device (ADR 1230 slice 6, mobile #532): materialises the
/// staged journal fragment and blobs into a persistent working store, lets the desktop resolve conflicts through the
/// shared resolver and merge-tool runner, applies under this device's signing key and discards the pending batch once
/// every entry applied. The pending batch itself is never mutated; a partially applied fragment stays here and the
/// server copy remains until its last entry completes.
/// </summary>
public sealed class OfflinePendingBatchSession
{
    private readonly OfflinePendingSyncClient _pending;
    private readonly OfflinePendingBatchState _state;
    private readonly OfflineWorkingStore _store;
    private readonly OfflineSyncSession _sync;

    private OfflinePendingBatchSession(OfflinePendingSyncClient pending, OfflinePendingBatchState state, OfflineWorkingStore store)
    {
        _pending = pending;
        _state = state;
        _store = store;
        _sync = OfflineSyncSession.Open(store);
    }

    public OfflinePendingBatchState State => _state;

    public OfflineWorkingStore Store => _store;

    public OfflineSyncSession Sync => _sync;

    /// <summary>
    /// Opens (or builds and reuses) the working store for one staged pending batch under
    /// <paramref name="directory"/> and downloads every uploaded blob the store does not hold yet.
    /// </summary>
    public static async Task<OfflinePendingBatchSession> OpenAsync(
        OfflinePendingSyncClient pending, OfflinePendingBatchState state, string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new OfflineSyncClientException("A pending batch working store needs a directory.");
        }

        OfflineWorkingStore store;
        if (File.Exists(Path.Combine(directory, "store.json")))
        {
            store = await OfflineWorkingStore.OpenAsync(directory, cancellationToken);
        }
        else
        {
            var entries = state.Entries.OrderBy(e => e.Sequence).Select(e => e.Entry()).ToList();
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                Put(zip, "manifest.json", JsonSerializer.Serialize(new
                {
                    formatVersion = 2,
                    name = string.IsNullOrWhiteSpace(state.DeviceName) ? $"Pending batch {state.BatchId:N}" : state.DeviceName,
                    offline = true,
                }, SyncJson.Options));
                Put(zip, SyncMetadata.JournalPath, Encoding.UTF8.GetString(SyncJournal.ToBytes(entries)));
            }

            store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(buffer.ToArray()), directory, $"Pending batch {state.BatchId:N}", cancellationToken);
        }

        foreach (var blob in state.Blobs)
        {
            if (blob.UploadedAt is null || await store.ReadLocalBlobAsync(blob.Sha256, cancellationToken) is not null)
            {
                continue;
            }

            var bytes = await pending.DownloadBlobAsync(blob, cancellationToken);
            var sha = await store.PutLocalBlobAsync(bytes, cancellationToken);
            if (!string.Equals(sha, blob.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new OfflineSyncClientException($"The downloaded pending blob '{blob.Sha256}' did not match its content hash.");
            }
        }

        return new OfflinePendingBatchSession(pending, state, store);
    }

    public Task<OfflineChangeList> ListAsync(CancellationToken cancellationToken = default) =>
        _sync.ListChangesAsync(cancellationToken);

    /// <summary>
    /// Submits every pending entry under <paramref name="key"/>; conflicts/refusals stay in the working store for
    /// resolution and the server pending batch is discarded once nothing remains.
    /// </summary>
    public async Task<OfflinePendingBatchApplyResult> ApplyAsync(
        IOfflineSigningKey key, ApiCore onlineCore, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(onlineCore);
        var rows = await _sync.ListChangesAsync(cancellationToken);
        if (rows.Rows.Count == 0)
        {
            await _pending.DiscardAsync(_state.SelfHref, cancellationToken);
            return new OfflinePendingBatchApplyResult(rows, null, true);
        }

        var keys = rows.Rows.Where(r => r.State is "pending" or "waiting")
            .Select(r => r.Entry.IdempotencyKey).ToList();
        if (keys.Count == 0)
        {
            return new OfflinePendingBatchApplyResult(rows, null, false);
        }

        var run = await _sync.SyncAsync(key, keys, onlineCore, cancellationToken);
        var after = await _sync.ListChangesAsync(cancellationToken);
        var completed = after.Rows.Count == 0;
        if (completed)
        {
            await _pending.DiscardAsync(_state.SelfHref, cancellationToken);
        }

        return new OfflinePendingBatchApplyResult(after, run, completed);
    }

    public async Task<OfflineChangeList> KeepServerAsync(Guid idempotencyKey, CancellationToken cancellationToken = default)
    {
        await _sync.KeepServerAsync(idempotencyKey, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    public async Task<OfflineChangeList> KeepLocalAsync(Guid idempotencyKey, OfflineSyncConflict conflict,
        CancellationToken cancellationToken = default)
    {
        await _sync.KeepLocalAsync(idempotencyKey, conflict, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    public async Task<OfflineChangeList> KeepBothAsync(Guid idempotencyKey, OfflineSyncConflict conflict,
        CancellationToken cancellationToken = default)
    {
        await _sync.KeepBothAsync(idempotencyKey, conflict, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    public async Task<OfflineChangeList> EditMergedIndexFieldAsync(Guid idempotencyKey, OfflineSyncConflict conflict,
        IReadOnlyList<string> mergedValues, CancellationToken cancellationToken = default)
    {
        await _sync.EditMergedIndexFieldAsync(idempotencyKey, conflict, mergedValues, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    public async Task<OfflineChangeList> FileDuplicateAsNewAsync(Guid idempotencyKey, OfflineSyncConflict conflict,
        CancellationToken cancellationToken = default)
    {
        await _sync.FileDuplicateAsNewAsync(idempotencyKey, conflict, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    public async Task<OfflineChangeList> RetargetAsync(Guid idempotencyKey, Guid newParentId,
        CancellationToken cancellationToken = default)
    {
        await _sync.RetargetAsync(idempotencyKey, newParentId, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    public async Task<OfflineChangeList> RetargetVersionAsNewDocumentAsync(Guid idempotencyKey, Guid newParentId, string name,
        Guid? maskVersionId = null, CancellationToken cancellationToken = default)
    {
        await _sync.RetargetVersionAsNewDocumentAsync(idempotencyKey, newParentId, name, maskVersionId, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Three-way merges a conflicted local version with the server's current version through the user's merge tool
    /// (base content is the entry's base version fetched from the server) and records the merged content for apply.
    /// </summary>
    public async Task<OfflineChangeList> MergeWithToolAsync(
        ApiCore onlineCore, Guid idempotencyKey, OfflineSyncConflict conflict, OfflineMergeToolCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onlineCore);
        ArgumentNullException.ThrowIfNull(conflict);
        ArgumentNullException.ThrowIfNull(command);
        var entry = (await _store.ReadJournalAsync(cancellationToken))
            .SingleOrDefault(e => e.IdempotencyKey == idempotencyKey)
            ?? throw new OfflineSyncResolutionException($"The journal has no pending entry with idempotency key {idempotencyKey}.");
        if (entry.Operation != SyncOperationKind.NewVersion || conflict.Kind != "version")
        {
            throw new OfflineMergeToolException("The merge tool resolves a conflicted new version only.");
        }

        var documentId = entry.Target.DocumentId
            ?? throw new OfflineMergeToolException("The version conflict names no document.");
        var serverVersion = conflict.VersionId
            ?? throw new OfflineMergeToolException("The conflict names no server version to merge against.");
        var payload = SyncJournal.PayloadOf<NewVersionPayload>(entry);
        var local = await _store.ReadLocalBlobAsync(payload.Sha256, cancellationToken)
            ?? throw new OfflineMergeToolException("The local version content is missing from the pending batch.");
        var baseContent = entry.Base?.VersionId is { } baseVersionId
            ? await OfflineServerContent.DownloadVersionAsync(onlineCore, documentId, baseVersionId, cancellationToken)
            : [];
        var server = await OfflineServerContent.DownloadVersionAsync(onlineCore, documentId, serverVersion, cancellationToken);
        await _sync.MergeWithToolAsync(idempotencyKey, conflict, command, baseContent, local, server,
            payload.FileExtension, payload.Comment, cancellationToken);
        return await _sync.ListChangesAsync(cancellationToken);
    }

    private static void Put(ZipArchive zip, string path, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }
}
