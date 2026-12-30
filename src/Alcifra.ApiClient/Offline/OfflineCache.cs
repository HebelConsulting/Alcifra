using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Something to keep: an offline export of a document or folder (core ADR 0927), as the server wrote it, or the
/// notification list, or documents to drop.
/// </summary>
/// <param name="Export">The export archive's bytes, merged into the copy as they are.</param>
/// <param name="Anchor">The document or folder the export was made of (its root).</param>
/// <param name="FolderRoot">The chosen folder it is kept for; null when it was opened.</param>
/// <param name="Removed">Documents to drop from the copy (deleted, newer, evicted, no longer readable).</param>
/// <param name="Opened">The user opened <paramref name="Anchor"/> just now; a refresh's export of it is not an opening.</param>
/// <remarks>Whatever the export carries sealed (content envelopes, its sealed index data and chat) is kept exactly as it
/// arrived and only ever opened in memory (core ADR 0931).</remarks>
public sealed record KeptItem(
    byte[]? Export = null,
    Guid? Anchor = null,
    Guid? FolderRoot = null,
    IReadOnlyList<CachedNotification>? Notifications = null,
    IReadOnlyList<Guid>? Removed = null,
    bool Opened = false);

/// <summary>
/// One profile's offline cache on a device (Mobile #5; moved into the shared client library in #520), kept in the
/// shared sealed working-store layout (core ADR 1230/1234): a store key whose private half is sealed to the user's
/// reader certificates (<see cref="OfflineStoreCrypto"/>), and an <see cref="OfflineWorkingStore"/> whose
/// <c>server-current</c> snapshot holds the merged export layout (core ADR 0924). Written without the card, read with
/// it.
/// </summary>
/// <remarks>
/// <para>
/// The user's certificates are kept beside it (public, the same set the server addresses envelopes to, core ADR 0922):
/// document mode seals each document's content to them, and the cache key's private half is sealed to them. When the
/// set changes, the private key is sealed to the new set the next time it is open in memory.
/// </para>
/// <para>The card is reached through <c>openWithCard</c> (the key dialog), so this class runs in tests with a fake card.
/// It opens several envelopes in one call, and an update of the copy (keeping, the journal, a refresh) runs in
/// <c>oneUpdate</c>, so the update asks for the PIN once (owner decision 2026-10-14).</para>
/// <para>
/// A cache written by an earlier app version (the v1 layout: <c>cache.pub</c>, <c>cache.key.p7m</c> and a sealed
/// <c>layout/</c>, <see cref="OfflineCacheLegacyCrypto"/>) is migrated into the shared layout on the first unlock:
/// nothing already kept is lost, and the old files go once the new store is written.
/// </para>
/// </remarks>
public sealed partial class OfflineCache
{
    private const string StoreFolder = "store";
    private const string ServerCurrentPrefix = "server-current";
    private const string JournalPrefix = "kept-";

    private readonly string _directory;
    private readonly Func<IReadOnlyList<byte[]>, CancellationToken, Task<IReadOnlyList<byte[]>>> _openWithCard;
    private readonly Func<Func<Task>, Task> _oneUpdate;
    private readonly Action? _locked;
    private OfflineWorkingStore? _store;
    private byte[]? _privateKey;
    private byte[]? _openingKey;   // document mode: held while the index files are read, then forgotten
    private readonly SemaphoreSlim _baseViewGate = new(1, 1);
    private IArchiveStorage? _sealedBaseOverlay;
    private long _sealedBaseLayoutVersion = -1;
    private IArchiveStorage? _readableBaseView;
    private long _readableBaseAdvancesVersion = -1;
    private long _readableBaseLayoutVersion = -1;

    /// <param name="openWithCard">Opens CMS envelopes with the user's card, all in one dialog (asks for it and its PIN).</param>
    /// <param name="oneUpdate">Runs an update as one request for the PIN; none: each opening asks on its own.</param>
    public OfflineCache(string directory, Func<IReadOnlyList<byte[]>, CancellationToken, Task<IReadOnlyList<byte[]>>> openWithCard,
        Func<Func<Task>, Task>? oneUpdate = null, Action? locked = null)
    {
        _directory = directory;
        _openWithCard = openWithCard;
        _oneUpdate = oneUpdate ?? (work => work());
        _locked = locked;
    }

    private async Task<byte[]> OpenWithCardAsync(byte[] envelope, CancellationToken cancellationToken) =>
        (await _openWithCard([envelope], cancellationToken))[0];

    /// <summary>The directory of the cache's active export layout (the working store's <c>server-current/</c> snapshot).</summary>
    public string LayoutDirectory => Path.Combine(StoreDirectory, ServerCurrentPrefix);

    private string StoreDirectory => Path.Combine(_directory, StoreFolder);

    private string BaseDirectory => Path.Combine(StoreDirectory, "base");

    private string PublicKeyPath => Path.Combine(_directory, "store-key.pub");

    private string PrivateKeyPath => Path.Combine(_directory, "store-key.p7m");

    private string CertificatesPath => Path.Combine(_directory, "certificates.pem");

    // The version-1 layout (an app before #520), kept readable and migrated on the first unlock.
    private string LegacyPublicKeyPath => Path.Combine(_directory, "cache.pub");

    private string LegacyPrivateKeyPath => Path.Combine(_directory, "cache.key.p7m");

    private string LegacyLayoutDirectory => Path.Combine(_directory, "layout");

    private string LegacyStatePath => Path.Combine(_directory, "state.json");

    private string LegacyJournalDirectory => Path.Combine(_directory, "journal");

    private static readonly JsonSerializerOptions JournalJson = new() { IncludeFields = true };

    private bool NewFormatExists => File.Exists(PublicKeyPath) && File.Exists(PrivateKeyPath);

    private bool LegacyExists => File.Exists(LegacyPublicKeyPath) && File.Exists(LegacyPrivateKeyPath);

    private bool IsLegacy => !NewFormatExists && LegacyExists;

    /// <summary>Whether a cache exists here (its keys were made), in the shared format or as a v1 cache awaiting migration.</summary>
    public bool Exists => NewFormatExists || LegacyExists;

    /// <summary>Whether the cache key is open in memory (session mode).</summary>
    public bool IsUnlocked => _privateKey is not null;

    public CacheUnlock Unlock { get; set; } = CacheUnlock.Session;

    /// <summary>Whether any content has been kept: the active layout carries its manifest.</summary>
    private bool HasContent =>
        File.Exists(Path.Combine(LayoutDirectory, "manifest.json"))
        || File.Exists(Path.Combine(BaseDirectory, "manifest.json"))
        || (IsLegacy && File.Exists(Path.Combine(LegacyLayoutDirectory, "manifest.json")));

    /// <summary>
    /// Makes the cache's keys if there are none, sealed to <paramref name="certificates"/>, and keeps the set for
    /// document mode. A changed set re-seals the private key when it is open, else at the next unlock.
    /// </summary>
    public void EnsureKeys(IReadOnlyList<X509Certificate2> certificates)
    {
        if (certificates.Count == 0)
        {
            throw new ArgumentException("A cache needs at least one of the user's certificates.", nameof(certificates));
        }

        Directory.CreateDirectory(_directory);
        var pem = string.Join('\n', certificates.Select(c => c.ExportCertificatePem()));
        var changed = !File.Exists(CertificatesPath) || File.ReadAllText(CertificatesPath) != pem;
        File.WriteAllText(CertificatesPath, pem);

        if (IsLegacy)
        {
            // A v1 cache keeps its own key files until the next unlock migrates it (#520): creating new keys now would
            // make the old layout unreadable without the card.
            return;
        }

        if (!NewFormatExists)
        {
            var (publicKey, privateKey) = OfflineStoreCrypto.NewKeyPair();
            File.WriteAllBytes(PrivateKeyPath, OfflineStoreCrypto.SealKeyToCertificates(privateKey, certificates));
            File.WriteAllBytes(PublicKeyPath, publicKey);
            CryptographicOperations.ZeroMemory(privateKey);
            return;
        }

        if (changed && _privateKey is { } open)
        {
            File.WriteAllBytes(PrivateKeyPath, OfflineStoreCrypto.SealKeyToCertificates(open, certificates));
        }
    }

    /// <summary>The certificates the cache is sealed to (what document mode seals content to).</summary>
    public IReadOnlyList<X509Certificate2> Certificates()
    {
        if (!File.Exists(CertificatesPath))
        {
            return [];
        }

        var collection = new X509Certificate2Collection();
        collection.ImportFromPem(File.ReadAllText(CertificatesPath));
        return [.. collection];
    }

    /// <summary>
    /// Seals one layout file for the writer: content in document mode to the certificates, everything else to the
    /// store key. The path is relative to <see cref="LayoutDirectory"/>.
    /// </summary>
    public byte[] Seal(string path, byte[] plain) => SealStore(StorePath(path), plain);

    /// <summary>Opens one layout file for the reader, asking for the card where it must (see <see cref="CacheUnlock"/>).</summary>
    public Task<byte[]> OpenAsync(string path, byte[] sealedFile, CancellationToken cancellationToken) =>
        OpenStoreAsync(StorePath(path), sealedFile, cancellationToken);

    private static string StorePath(string layoutRelative) => $"{ServerCurrentPrefix}/{layoutRelative}";

    private static bool IsContentPath(string storePath)
    {
        var path = storePath.StartsWith($"{ServerCurrentPrefix}/", StringComparison.Ordinal)
            ? storePath[($"{ServerCurrentPrefix}/".Length)..]
            : storePath.StartsWith("base/", StringComparison.Ordinal)
                ? storePath["base/".Length..]
                : storePath;
        return path.StartsWith("blobs/", StringComparison.Ordinal);
    }

    private byte[] SealStore(string storePath, byte[] plain) =>
        Unlock == CacheUnlock.Document && IsContentPath(storePath)
            ? [OfflineCacheLegacyCrypto.ToCertificates, .. OfflineStoreCrypto.SealKeyToCertificates(plain, Certificates())]
            : OfflineStoreCrypto.SealToKey(PublicKeyBytes(), storePath, plain);

    private async Task<byte[]> OpenStoreAsync(string storePath, byte[] sealedFile, CancellationToken cancellationToken)
    {
        if (sealedFile.Length > 0 && sealedFile[0] == OfflineCacheLegacyCrypto.ToCertificates)
        {
            return await OpenWithCardAsync(sealedFile[1..], cancellationToken);
        }

        var key = _privateKey ?? _openingKey ?? await UnlockAsync(cancellationToken);
        return OfflineStoreCrypto.OpenWithKey(key, storePath, sealedFile);
    }

    private byte[] PublicKeyBytes() => File.ReadAllBytes(PublicKeyPath);

    /// <summary>Opens the cache key with the card; in session mode it stays open until <see cref="Lock"/>.</summary>
    public async Task<byte[]> UnlockAsync(CancellationToken cancellationToken = default)
    {
        if (IsLegacy)
        {
            return await MigrateLegacyAsync(cancellationToken);
        }

        var key = await OpenWithCardAsync(await File.ReadAllBytesAsync(PrivateKeyPath, cancellationToken), cancellationToken);
        if (Certificates() is { Count: > 0 } current)
        {
            // Sealed to the set as it is now: a key enrolled since opens it from here on, a revoked one no longer does.
            File.WriteAllBytes(PrivateKeyPath, OfflineStoreCrypto.SealKeyToCertificates(key, current));
        }

        if (Unlock == CacheUnlock.Session)
        {
            _privateKey = key;
        }

        return key;
    }

    // The v1 -> shared migration (#520): open the old key with the card, reseal every kept file into the working store's
    // server-current snapshot, carry the bookkeeping and the locked journal over, write the new key and remove v1.
    private async Task<byte[]> MigrateLegacyAsync(CancellationToken cancellationToken)
    {
        var oldKey = await OpenWithCardAsync(await File.ReadAllBytesAsync(LegacyPrivateKeyPath, cancellationToken), cancellationToken);
        var certificates = Certificates();
        if (certificates.Count == 0)
        {
            throw new OfflineLazyCacheException("A version-1 offline cache cannot be migrated without its certificates.");
        }

        var (publicKey, privateKey) = OfflineStoreCrypto.NewKeyPair();
        var store = await OfflineWorkingStore.CreateEmptyAsync(
            StoreDirectory,
            Name,
            (path, plain) => OfflineStoreCrypto.SealToKey(publicKey, path, plain),
            static (path, _, _) => Task.FromException<byte[]>(new InvalidOperationException($"'{path}' cannot be read while the cache migrates.")),
            cancellationToken);
        if (Directory.Exists(LegacyLayoutDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(LegacyLayoutDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(LegacyLayoutDirectory, file).Replace(Path.DirectorySeparatorChar, '/');
                var raw = await File.ReadAllBytesAsync(file, cancellationToken);
                var stored = raw.Length > 0 && raw[0] == OfflineCacheLegacyCrypto.ToCertificates
                    ? raw
                    : OfflineStoreCrypto.SealToKey(publicKey, StorePath(relative), OfflineCacheLegacyCrypto.OpenWithCacheKey(oldKey, relative, raw));
                var target = Path.Combine(LayoutDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllBytesAsync(target, stored, cancellationToken);
            }
        }

        if (File.Exists(LegacyStatePath))
        {
            var plain = OfflineCacheLegacyCrypto.OpenWithCacheKey(oldKey, "state.json", await File.ReadAllBytesAsync(LegacyStatePath, cancellationToken));
            await store.WriteSyncStateAsync(CacheState.SyncStateName, plain, cancellationToken);
        }

        if (Directory.Exists(LegacyJournalDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(LegacyJournalDirectory).Order(StringComparer.Ordinal))
            {
                var oldName = Path.GetFileName(file);
                var plain = OfflineCacheLegacyCrypto.OpenWithCacheKey(oldKey, $"journal/{oldName}", await File.ReadAllBytesAsync(file, cancellationToken));
                var newName = oldName.StartsWith(JournalPrefix, StringComparison.Ordinal) ? oldName : $"{JournalPrefix}{oldName}";
                await store.WriteSyncStateAsync(newName, plain, cancellationToken);
            }
        }

        File.WriteAllBytes(PublicKeyPath, publicKey);
        File.WriteAllBytes(PrivateKeyPath, OfflineStoreCrypto.SealKeyToCertificates(privateKey, certificates));
        _store = null;
        ClearBaseView();
        if (Directory.Exists(LegacyLayoutDirectory))
        {
            Directory.Delete(LegacyLayoutDirectory, recursive: true);
        }

        if (Directory.Exists(LegacyJournalDirectory))
        {
            Directory.Delete(LegacyJournalDirectory, recursive: true);
        }

        foreach (var path in new[] { LegacyStatePath, LegacyPublicKeyPath, LegacyPrivateKeyPath })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        CryptographicOperations.ZeroMemory(oldKey);
        if (Unlock == CacheUnlock.Session)
        {
            _privateKey = privateKey;
        }

        return privateKey;
    }

    /// <summary>Forgets the open cache key (the user locked it, the timer ended, or the app went away).</summary>
    public void Lock()
    {
        if (_privateKey is { } key)
        {
            CryptographicOperations.ZeroMemory(key);
        }

        _privateKey = null;
        ClearBaseView();
        _locked?.Invoke();   // the session's PIN goes with it (core ADR 0931)
    }

    private void ClearBaseView()
    {
        _sealedBaseOverlay = null;
        _sealedBaseLayoutVersion = -1;
        _readableBaseView = null;
        _readableBaseAdvancesVersion = -1;
        _readableBaseLayoutVersion = -1;
    }

    /// <summary>
    /// The cache as an archive the offline responder reads: the immutable base snapshot with pending edits overlaid
    /// while a journal holds entries, else the refreshed server-current snapshot, else the base snapshot.
    /// </summary>
    public Task<OfflineArchive> ArchiveAsync(CancellationToken cancellationToken = default) =>
        ReadArchiveAsync(Author, cancellationToken);

    /// <summary>The cache as an archive with the pending-edit overlay, refreshing the responder after an edit.</summary>
    public Task<OfflineArchive> WorkingArchiveAsync(OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default) =>
        ReadArchiveAsync(author ?? Author, cancellationToken);

    /// <summary>The pending journal count seen when the archive was last read (null before any read).</summary>
    public int? LastArchivePendingEdits { get; private set; }

    private Task<OfflineArchive> ReadArchiveAsync(OfflineSnapshotAuthor? author, CancellationToken cancellationToken) =>
        InOneUpdateAsync(() => OpeningAsync(() => ReadArchiveCoreAsync(author, cancellationToken), cancellationToken));

    private async Task<OfflineArchive> ReadArchiveCoreAsync(OfflineSnapshotAuthor? author, CancellationToken cancellationToken)
    {
        await ApplyJournalAsync(cancellationToken);
        var store = await OpenOrCreateStoreAsync(cancellationToken);
        var journal = await store.ReadJournalAsync(cancellationToken);
        LastArchivePendingEdits = journal.Count;
        if (journal.Count > 0)
        {
            var snapshot = await OfflineWorkingSnapshot.OpenAsync(store, author, cancellationToken);
            return await OfflineArchive.OpenAsync(snapshot, cancellationToken);
        }

        if (File.Exists(Path.Combine(LayoutDirectory, "manifest.json")))
        {
            var layout = new DirectoryArchiveStorage(LayoutDirectory, OpenAsync);
            return await OfflineArchive.OpenAsync(await WithSealedRowsAsync(store, layout, cancellationToken), cancellationToken);
        }

        if (File.Exists(Path.Combine(BaseDirectory, "manifest.json")))
        {
            return await OfflineArchive.OpenAsync(await ReadableBaseAsync(store, cancellationToken), cancellationToken);
        }

        return await OfflineArchive.OpenAsync(new DirectoryArchiveStorage(LayoutDirectory, OpenAsync), cancellationToken);
    }

    private string SealedPartPath(Guid anchor, bool fromBase) =>
        Path.Combine(fromBase ? BaseDirectory : LayoutDirectory, "sealed", $"{anchor:N}.p7m");

    // An export's sealed index data and chat, kept as the server sent them (core ADR 0931): inside the copy's own file
    // encryption like every file, never opened and re-wrapped. Null removes it.
    private void KeepSealedPart(Guid anchor, byte[]? sealedPart)
    {
        var path = SealedPartPath(anchor, fromBase: false);
        if (sealedPart is null)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, SealStore(StorePath($"sealed/{anchor:N}.p7m"), sealedPart));
    }

    // Opening the copy opens every kept sealed part with the key, in ONE action (one PIN, owner decision 2026-10-15), into
    // memory only; their rows join the copy's plain ones, a later export's rows replacing an earlier one's.
    private async Task<IArchiveStorage> WithSealedRowsAsync(OfflineWorkingStore store, IArchiveStorage layout, CancellationToken cancellationToken)
    {
        var state = await ReadStateAsync(store, cancellationToken) ?? new CacheState();
        var sealedPaths = (await layout.ListAsync("sealed/", cancellationToken))
            .Where(path => path.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Path: path, Anchor: Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var id) ? id : Guid.Empty))
            .Where(p => p.Anchor != Guid.Empty)
            .OrderBy(p => state.SealedParts.TryGetValue(p.Anchor, out var entry) ? entry.Order : long.MaxValue)
            .ThenBy(p => p.Path, StringComparer.Ordinal)
            .ToList();
        var parts = new List<(SealedPartEntry Entry, byte[] Cms)>();
        foreach (var (path, anchor) in sealedPaths)
        {
            if (await layout.ReadAsync(path, cancellationToken) is { } kept)
            {
                // The state's subtree is a hint for older sealed parts that carried only the content rows; the
                // opened part's own full files decide what it covers. A part the state no longer names still
                // overlays a base snapshot that kept it (the export as it arrived).
                var entry = state.SealedParts.TryGetValue(anchor, out var known) ? known : new SealedPartEntry(0, []);
                parts.Add((entry, SmimeEnvelope.Cms(kept)));
            }
        }

        // Module sections the server sealed (#2646): their entries are S/MIME envelopes too; opening them with the
        // sealed parts in the same one card action gives the module client its plaintext bytes in memory only.
        var moduleEnvelopes = new List<(string Path, byte[] Cms)>();
        if (await layout.ReadAsync("tree/module-sections.jsonl", cancellationToken) is { } sectionBytes)
        {
            foreach (var line in System.Text.Encoding.UTF8.GetString(sectionBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var row = System.Text.Json.JsonDocument.Parse(line);
                var element = row.RootElement;
                if (!(element.TryGetProperty("sealed", out var sealedEntry) && sealedEntry.ValueKind == System.Text.Json.JsonValueKind.True)
                    || !element.TryGetProperty("pathPrefix", out var prefix) || prefix.ValueKind != System.Text.Json.JsonValueKind.String
                    || prefix.GetString() is not { Length: > 0 } pathPrefix)
                {
                    continue;
                }

                foreach (var path in await layout.ListAsync(pathPrefix, cancellationToken))
                {
                    if (await layout.ReadAsync(path, cancellationToken) is { } envelope)
                    {
                        moduleEnvelopes.Add((path, SmimeEnvelope.Cms(envelope)));
                    }
                }
            }
        }

        if (parts.Count == 0 && moduleEnvelopes.Count == 0)
        {
            return layout;
        }

        var envelopes = parts.Select(p => p.Cms).Concat(moduleEnvelopes.Select(m => m.Cms)).ToList();
        var opened = await _openWithCard(envelopes, cancellationToken);
        var openedFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < moduleEnvelopes.Count; i++)
        {
            openedFiles[moduleEnvelopes[i].Path] = SmimeEnvelope.Payload(opened[parts.Count + i]).Bytes;
        }

        return await SealedRows.OverAsync(layout,
            [.. parts.Select((p, i) => (p.Entry.Subtree, SmimeEnvelope.Payload(opened[i]).Bytes))], openedFiles, cancellationToken);
    }

    // The base as editing and sync read it (ADR 1230, ADR 1215): the plain base snapshot plus the opened sealed parts
    // and sealed module sections in memory, then the sealed advance log re-applied on top. Cached while the key is
    // open; an export's sealed part is never rewritten, even after a sync applies entries.
    private async Task<IArchiveStorage> ReadableBaseAsync(OfflineWorkingStore store, CancellationToken cancellationToken)
    {
        await _baseViewGate.WaitAsync(cancellationToken);
        try
        {
            var layoutVersion = store.BaseLayoutVersion;
            if (_sealedBaseOverlay is null || _sealedBaseLayoutVersion != layoutVersion)
            {
                _sealedBaseOverlay = await WithSealedRowsAsync(store, store.Base, cancellationToken);
                _sealedBaseLayoutVersion = layoutVersion;
                _readableBaseView = null;
            }

            var advancesVersion = store.BaseAdvancesVersion;
            if (_readableBaseView is null || _readableBaseAdvancesVersion != advancesVersion || _readableBaseLayoutVersion != layoutVersion)
            {
                var advances = await store.ReadBaseAdvancesAsync(cancellationToken);
                _readableBaseView = advances.Count == 0
                    ? _sealedBaseOverlay
                    : await OfflineBaseAdvancer.OverlayAsync(_sealedBaseOverlay, advances, cancellationToken);
                _readableBaseAdvancesVersion = advancesVersion;
                _readableBaseLayoutVersion = layoutVersion;
            }

            return _readableBaseView;
        }
        finally
        {
            _baseViewGate.Release();
        }
    }

    private async Task<T> InOneUpdateAsync<T>(Func<Task<T>> work)
    {
        T result = default!;
        await _oneUpdate(async () => result = await work());
        return result;
    }

    /// <summary>The user's personal space, learned online, so the copy shows it first as the tree does.</summary>
    public Guid? PersonalRoot { get; set; }

    /// <summary>What the cache is called in the "Offline: …" banner.</summary>
    public string Name { get; set; } = "Offline copies";

    // Opening reads several index files: in document mode the card is asked once for all of them, not once per file
    // (session mode keeps the key anyway). Content read later still asks every time.
    private async Task<T> OpeningAsync<T>(Func<Task<T>> open, CancellationToken cancellationToken)
    {
        if (_privateKey is not null || !HasContent)
        {
            return await open();
        }

        if (Unlock == CacheUnlock.Session)
        {
            await UnlockAsync(cancellationToken);   // kept open: the session's one prompt
            return await open();
        }

        _openingKey = await UnlockAsync(cancellationToken);
        try
        {
            return await open();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(_openingKey);
            _openingKey = null;
            ClearBaseView();   // document mode: the opened sealed rows go with the key (core ADR 0931)
        }
    }

    /// <summary>
    /// Keeps <paramref name="item"/> without asking for the card. When the layout can be written now (the cache key is
    /// open, or nothing was kept yet, and the export carries nothing only the card opens) it goes straight in;
    /// otherwise it waits in the journal, sealed to the cache key's public half, and goes in the next time the cache is
    /// opened with the card, its sealed part opened with everything else that update opens.
    /// </summary>
    public async Task KeepAsync(KeptItem item, CancellationToken cancellationToken = default)
    {
        if (_privateKey is not null || !HasContent)
        {
            await _oneUpdate(async () =>
            {
                var session = await OpenSessionAsync(cancellationToken);
                await session.ApplyAsync(item, DateTimeOffset.UtcNow, cancellationToken);
                await session.SaveAsync(cancellationToken);
            });
            return;
        }

        // One entry per subject: keeping the same document (or the list) again replaces what waits for it.
        var subject = item.Anchor?.ToString("N") ?? (item.Notifications is not null ? "notifications" : $"removed{Guid.NewGuid():N}");
        var plain = JsonSerializer.SerializeToUtf8Bytes(item, JournalJson);
        if (IsLegacy)
        {
            Directory.CreateDirectory(LegacyJournalDirectory);
            foreach (var earlier in Directory.GetFiles(LegacyJournalDirectory, $"*-{subject}"))
            {
                File.Delete(earlier);
            }

            var entry = $"{DateTime.UtcNow.Ticks:D19}-{subject}";
            await File.WriteAllBytesAsync(Path.Combine(LegacyJournalDirectory, entry),
                OfflineCacheLegacyCrypto.SealToCacheKey(File.ReadAllBytes(LegacyPublicKeyPath), $"journal/{entry}", plain), cancellationToken);
            return;
        }

        var syncDirectory = Path.Combine(StoreDirectory, "sync");
        Directory.CreateDirectory(syncDirectory);
        foreach (var earlier in Directory.GetFiles(syncDirectory).Where(f =>
                     Path.GetFileName(f).StartsWith(JournalPrefix, StringComparison.Ordinal)
                     && Path.GetFileName(f).EndsWith($"-{subject}", StringComparison.Ordinal)))
        {
            File.Delete(earlier);
        }

        var name = $"{JournalPrefix}{DateTime.UtcNow.Ticks:D19}-{subject}";
        var sealedItem = OfflineStoreCrypto.SealToKey(PublicKeyBytes(), $"sync/{name}", plain);
        await File.WriteAllBytesAsync(Path.Combine(syncDirectory, name), sealedItem, cancellationToken);
    }

    // The journal's entries, oldest first, into the layout; called while the key is open, so nothing asks again.
    private async Task ApplyJournalAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(StoreDirectory, "store.json")))
        {
            return;
        }

        var store = await OpenOrCreateStoreAsync(cancellationToken);
        if (!Directory.Exists(store.SyncDirectory))
        {
            return;
        }

        var entries = Directory.GetFiles(store.SyncDirectory)
            .Select(file => Path.GetFileName(file))
            .Where(name => name.StartsWith(JournalPrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (entries.Count == 0)
        {
            return;
        }

        var session = await OpenSessionAsync(cancellationToken);
        var waiting = new List<(KeptItem Item, DateTimeOffset KeptAt)>();
        foreach (var name in entries)
        {
            var plain = await store.ReadSyncStateAsync(name, cancellationToken)
                ?? throw new OfflineLazyCacheException($"The offline cache journal entry '{name}' is missing.");
            var ticks = long.Parse(name[JournalPrefix.Length..(JournalPrefix.Length + 19)], CultureInfo.InvariantCulture);
            waiting.Add((JsonSerializer.Deserialize<KeptItem>(plain, JournalJson)!, new DateTimeOffset(ticks, TimeSpan.Zero)));
        }

        foreach (var (item, keptAt) in waiting)
        {
            await session.ApplyAsync(item, keptAt, cancellationToken);
        }

        await session.SaveAsync(cancellationToken);
        foreach (var name in entries)
        {
            await store.DeleteSyncStateAsync(name, cancellationToken);
        }
    }

    /// <summary>
    /// Stores a preview generated on this device (installed suite or quick look) in the cache's layout (ADR 1270
    /// §1/§2/§4): the server-current previews row and its blob, sealed on the device to the certificates the cache
    /// is sealed to when the content is enveloped. The kept document's preview bytes grow by what was added, so the
    /// size limit counts the generated preview. Returns null when the version is not kept in this cache.
    /// </summary>
    public Task<StoredGeneratedPreview?> StoreGeneratedPreviewAsync(
        Guid versionId,
        Alcifra.Presentation.OfficePreviewSource source,
        byte[] content,
        string fileExtension,
        string? contentType = null,
        CancellationToken cancellationToken = default) =>
        WithKeyAsync(async () =>
        {
            var store = await OpenOrCreateStoreAsync(cancellationToken);
            var stored = await store.StoreGeneratedPreviewAsync(
                versionId, source, content, fileExtension, contentType, Certificates(), cancellationToken);
            if (stored is not null)
            {
                var state = await ReadStateAsync(store, cancellationToken) ?? new CacheState();
                if (state.Documents.TryGetValue(stored.DocumentId, out var kept))
                {
                    state.Documents[stored.DocumentId] = kept with
                    {
                        PreviewsBytes = Math.Max(0, kept.PreviewsBytes + stored.BytesAdded),
                    };
                    WriteState(store, state.ToBytes());
                }
            }

            return stored;
        }, cancellationToken);

    /// <summary>
    /// The layout and its bookkeeping, open together for one round of changes (keeping, the journal, a refresh). Needs
    /// the cache key unless nothing was kept yet: callers are inside an unlock (<see cref="WithKeyAsync{T}"/>).
    /// </summary>
    public async Task<CacheSession> OpenSessionAsync(CancellationToken cancellationToken = default)
    {
        var store = await OpenOrCreateStoreAsync(cancellationToken);
        var merger = await store.OpenServerCurrentMergerAsync(PersonalRoot, cancellationToken);
        var state = await ReadStateAsync(store, cancellationToken) ?? new CacheState();
        return new CacheSession(merger, state, bytes => WriteState(store, bytes), KeepSealedPart);
    }

    private async Task<OfflineWorkingStore> OpenOrCreateStoreAsync(CancellationToken cancellationToken)
    {
        if (_store is not null)
        {
            return _store;
        }

        var metadata = Path.Combine(StoreDirectory, "store.json");
        _store = File.Exists(metadata)
            ? await OfflineWorkingStore.OpenAsync(StoreDirectory, SealStore, OpenStoreAsync, cancellationToken, ResealForCopy)
            : await OfflineWorkingStore.CreateEmptyAsync(StoreDirectory, Name, SealStore, OpenStoreAsync, cancellationToken, ResealForCopy);
        _store.ReadableBaseProvider = ct => ReadableBaseAsync(_store, ct);
        return _store;
    }

    private static async Task<CacheState?> ReadStateAsync(OfflineWorkingStore store, CancellationToken cancellationToken)
    {
        var bytes = await store.ReadSyncStateAsync(CacheState.SyncStateName, cancellationToken);
        return bytes is null ? null : CacheState.FromBytes(bytes);
    }

    private void WriteState(OfflineWorkingStore store, byte[] bytes)
    {
        var target = Path.Combine(store.SyncDirectory, CacheState.SyncStateName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.tmp";
        File.WriteAllBytes(temporary, SealStore($"sync/{CacheState.SyncStateName}", bytes));
        File.Move(temporary, target, overwrite: true);
    }

    /// <summary>
    /// The password stores whose kept entries were dropped (#159), by name, for the offline Passwords list to say why
    /// they are missing. Reads only the sealed bookkeeping, never the layout; empty while the copy is locked.
    /// </summary>
    public async Task<IReadOnlyList<string>> DroppedStoresAsync(CancellationToken cancellationToken = default)
    {
        var statePath = Path.Combine(StoreDirectory, "sync", CacheState.SyncStateName);
        if ((_privateKey ?? _openingKey) is null || !File.Exists(statePath))
        {
            return [];
        }

        var bytes = await OpenStoreAsync($"sync/{CacheState.SyncStateName}", await File.ReadAllBytesAsync(statePath, cancellationToken), cancellationToken);
        var state = CacheState.FromBytes(bytes);
        return [.. state.DroppedStores.Values.Order(StringComparer.CurrentCulture)];
    }

    /// <summary>
    /// Runs <paramref name="work"/> with the cache key open: asks for the card once (none if it is already open, or
    /// nothing was kept yet), and in document mode forgets the key again afterwards.
    /// </summary>
    public Task<T> WithKeyAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default) =>
        InOneUpdateAsync(() => OpeningAsync(async () =>
        {
            await ApplyJournalAsync(cancellationToken);
            return await work();
        }, cancellationToken));

    /// <summary>Removes the whole cache (the profile is deleted, or the user switched it off).</summary>
    public void Forget()
    {
        Lock();
        _store = null;
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
