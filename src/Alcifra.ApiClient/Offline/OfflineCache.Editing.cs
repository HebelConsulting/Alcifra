namespace Alcifra.ApiClient.Offline;

// Offline write-back over the phone profile cache (ADR 1230, mobile #532): the cache's working store is the same
// sealed store the desktop and CLI edit, so the phone edits the cached copy automatically without a separate format.
public sealed partial class OfflineCache
{
    /// <summary>The local author recorded on rows the pending-edit overlay creates (display name only; optional).</summary>
    public OfflineSnapshotAuthor? Author { get; set; }

    /// <summary>How many pending edits the cache's journal holds (0 when nothing was edited).</summary>
    public Task<int> PendingEditCountAsync(CancellationToken cancellationToken = default) =>
        InOneUpdateAsync(() => OpeningAsync(async () =>
        {
            if (!File.Exists(Path.Combine(StoreDirectory, "store.json")))
            {
                return 0;
            }

            var store = await OpenOrCreateStoreAsync(cancellationToken);
            return (await store.ReadJournalAsync(cancellationToken)).Count;
        }, cancellationToken));

    /// <summary>Whether the cache holds edits not yet synchronised to the installation.</summary>
    public async Task<bool> HasPendingEditsAsync(CancellationToken cancellationToken = default) =>
        await PendingEditCountAsync(cancellationToken) > 0;

    /// <summary>
    /// Opens the shared edit session over the cache's sealed working store. When no edit is pending the refreshed
    /// server-current snapshot becomes the base first, so edits are measured against what the person last saw.
    /// </summary>
    public Task<OfflineEditSession> OpenEditSessionAsync(OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default) =>
        WithEditSessionAsync(session => Task.FromResult(session), author, cancellationToken);

    /// <summary>
    /// Runs one edit with the cache key open once, over the working store promoted to the current snapshot when the
    /// journal is empty. The journal entry lands in the same store the shared sync session signs and applies.
    /// </summary>
    public async Task<T> WithEditSessionAsync<T>(
        Func<OfflineEditSession, Task<T>> work, OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default) =>
        (await WithEditSessionAndArchiveAsync(work, author, cancellationToken)).Result;

    /// <summary>
    /// Runs one edit and reads the updated archive with the cache key opened once, so a host refreshes its offline
    /// responder without asking for the card a second time (the phone's document mode asks per content read).
    /// </summary>
    public Task<(T Result, OfflineArchive Archive)> WithEditSessionAndArchiveAsync<T>(
        Func<OfflineEditSession, Task<T>> work, OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InOneUpdateAsync(() => OpeningAsync(async () =>
        {
            var store = await OpenOrCreateStoreAsync(cancellationToken);
            await PrepareBaseAsync(store, cancellationToken);
            var session = await OfflineEditSession.OpenAsync(store, author ?? Author, cancellationToken);
            var result = await work(session);
            var archive = await ReadArchiveCoreAsync(author ?? Author, cancellationToken);
            return (result, archive);
        }, cancellationToken));
    }

    /// <summary>Opens the shared sync coordinator over the cache's working store (the journal, base and local blobs).</summary>
    public Task<OfflineSyncSession> OpenSyncSessionAsync(OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default) =>
        InOneUpdateAsync(() => OpeningAsync(async () =>
        {
            var store = await OpenOrCreateStoreAsync(cancellationToken);
            return OfflineSyncSession.Open(store, author ?? Author);
        }, cancellationToken));

    /// <summary>
    /// Runs one sync action with the cache key open once and the coordinator freshly loaded (a signed batch kept for
    /// retry lives on the coordinator, so a host holds one and calls <see cref="WithKeyAsync{T}"/> around its actions
    /// instead). The base is not promoted: sync only reads the working store as it stands.
    /// </summary>
    public Task<T> WithSyncSessionAsync<T>(
        Func<OfflineSyncSession, Task<T>> work, OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InOneUpdateAsync(() => OpeningAsync(async () =>
        {
            var store = await OpenOrCreateStoreAsync(cancellationToken);
            return await work(OfflineSyncSession.Open(store, author ?? Author));
        }, cancellationToken));
    }

    /// <summary>
    /// Runs one sync action that needs both the editor's base state and the coordinator (resolving a duplicate
    /// content conflict, whose merge plan is measured against the base) with the cache key open once.
    /// </summary>
    public Task<T> WithSessionsAsync<T>(
        Func<OfflineEditSession, OfflineSyncSession, Task<T>> work, OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InOneUpdateAsync(() => OpeningAsync(async () =>
        {
            var store = await OpenOrCreateStoreAsync(cancellationToken);
            await PrepareBaseAsync(store, cancellationToken);
            var editor = await OfflineEditSession.OpenAsync(store, author ?? Author, cancellationToken);
            var sync = OfflineSyncSession.Open(store, author ?? Author);
            return await work(editor, sync);
        }, cancellationToken));
    }

    private async Task PrepareBaseAsync(OfflineWorkingStore store, CancellationToken cancellationToken)
    {
        var journal = await store.ReadJournalAsync(cancellationToken);
        if (journal.Count > 0)
        {
            return;
        }

        if (File.Exists(Path.Combine(LayoutDirectory, "manifest.json")))
        {
            await store.PromoteServerCurrentToBaseAsync(cancellationToken);
        }
    }

    // Copies a sealed file between the store's snapshots: a certificate-sealed content file is a path-independent
    // envelope and moves as it is (no card prompt); a store-key file is re-sealed under its new path.
    private byte[] ResealForCopy(string fromStorePath, string toStorePath, byte[] raw)
    {
        if (raw.Length == 0 || raw[0] == OfflineCacheLegacyCrypto.ToCertificates || raw[0] != OfflineStoreCrypto.ToStoreKey)
        {
            return raw;
        }

        var key = _privateKey ?? _openingKey
            ?? throw new OfflineWorkingStoreException("The cache key is not open for the copy.");
        return SealStore(toStorePath, OfflineStoreCrypto.OpenWithKey(key, fromStorePath, raw));
    }
}
