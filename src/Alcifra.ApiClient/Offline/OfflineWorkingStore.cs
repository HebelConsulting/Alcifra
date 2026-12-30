using System.Security.Cryptography;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The editable local copy of an offline archive or lazy cache (ADR 1230): an immutable <c>base</c> snapshot, the
/// overlay <c>sync/journal.jsonl</c>, local <c>blobs/</c>, and a separate <c>server-current</c> snapshot refreshed
/// online. The signed <c>.alcifra</c> container is never modified.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout.</b> <c>store.json</c> (kind, format version, name), <c>base/</c> (the export layout edits were made
/// against), <c>server-current/</c> (the online refresh, merged like a lazy cache), <c>sync/journal.jsonl</c> (the
/// hash-chained overlay), and <c>blobs/&lt;sha256&gt;</c> (new local content). Every file is written through
/// <c>seal</c> and read back through <c>open</c>, with its store-relative path, so a host can encrypt the store with
/// the user's key while the format stays legible to a plain one.
/// </para>
/// <para>
/// <b>Refresh touches <c>server-current/</c> only.</b> It copies <c>base/</c> once (if no current snapshot exists),
/// then merges the new export there. The base snapshot, the journal and local blobs are never erased by a refresh
/// (ADR 1230).
/// </para>
/// </remarks>
public sealed partial class OfflineWorkingStore
{
    public const int FormatVersion = 1;

    private const string StoreMetadataPath = "store.json";
    private const string BasePrefix = "base";
    private const string ServerCurrentPrefix = "server-current";
    private const string LocalBlobsPrefix = "blobs";

    private static readonly JsonSerializerOptions Json = SyncJson.Options;

    private readonly string _directory;
    private readonly string _name;
    private readonly Func<string, byte[], byte[]> _seal;
    private readonly Func<string, byte[], CancellationToken, Task<byte[]>> _open;
    private readonly Func<string, string, byte[], byte[]>? _copySealed;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _baseLayoutVersion;
    private long _baseAdvancesVersion;
    private const string BaseAdvancesState = "base-advances";

    private sealed record StoreMetadata(int FormatVersion, string Kind, string Name, DateTimeOffset CreatedAt, Guid JournalId = default);

    private OfflineWorkingStore(string directory, string name, Func<string, byte[], byte[]> seal,
        Func<string, byte[], CancellationToken, Task<byte[]>> open, Guid journalId,
        Func<string, string, byte[], byte[]>? copySealed = null)
    {
        _directory = Path.GetFullPath(directory);
        _name = name;
        _seal = seal;
        _open = open;
        _copySealed = copySealed;
        JournalId = journalId;
    }

    /// <summary>The store's directory.</summary>
    public string DirectoryPath => _directory;

    /// <summary>The name the store carries (the archive's or cache's name).</summary>
    public string Name => _name;

    /// <summary>The journal id signed with every batch header (ADR 1230).</summary>
    public Guid JournalId { get; }

    /// <summary>The immutable export snapshot the local edits were made against.</summary>
    public IArchiveStorage Base => new DirectoryArchiveStorage(Path.Combine(_directory, BasePrefix), OpenFor(BasePrefix));

    /// <summary>
    /// Resolves the base as the editor and the sync coordinator read it: the plain base snapshot, or the host's
    /// in-memory overlay when the base carries sealed parts that must be opened only in memory (core ADR 0931, ADR 1215).
    /// </summary>
    public Task<IArchiveStorage> ReadableBaseAsync(CancellationToken cancellationToken = default) =>
        ReadableBaseProvider is { } provider ? provider(cancellationToken) : Task.FromResult(Base);

    /// <summary>Set by the phone cache so editing/sync see its opened sealed parts and applied base advances.</summary>
    internal Func<CancellationToken, Task<IArchiveStorage>>? ReadableBaseProvider { get; set; }

    /// <summary>Changes when the raw base layout is replaced (a promotion or a base file write).</summary>
    internal long BaseLayoutVersion => Interlocked.Read(ref _baseLayoutVersion);

    /// <summary>Changes when entries are appended to the base advance log.</summary>
    internal long BaseAdvancesVersion => Interlocked.Read(ref _baseAdvancesVersion);

    /// <summary>Whether an online refresh has created a separate current-server snapshot.</summary>
    public bool HasServerCurrent => File.Exists(Path.Combine(_directory, ServerCurrentPrefix, "manifest.json"));

    /// <summary>
    /// The latest snapshot observed online; the base snapshot until the first refresh has materialized one.
    /// </summary>
    public IArchiveStorage ServerCurrent => HasServerCurrent
        ? new DirectoryArchiveStorage(Path.Combine(_directory, ServerCurrentPrefix), OpenFor(ServerCurrentPrefix))
        : Base;

    /// <summary>Opens an existing plain (unsealed) working store.</summary>
    public static Task<OfflineWorkingStore> OpenAsync(string directory, CancellationToken cancellationToken = default) =>
        OpenAsync(directory, IdentitySeal, IdentityOpen, cancellationToken);

    /// <summary>Opens an existing working store installed under <paramref name="directory"/>.</summary>
    public static async Task<OfflineWorkingStore> OpenAsync(
        string directory,
        Func<string, byte[], byte[]> seal,
        Func<string, byte[], CancellationToken, Task<byte[]>> open,
        CancellationToken cancellationToken = default,
        Func<string, string, byte[], byte[]>? copySealed = null)
    {
        var metadata = await ReadStoreMetadataAsync(directory, open, cancellationToken)
            ?? throw new OfflineWorkingStoreException($"The directory '{directory}' holds no working store.");
        if (metadata.FormatVersion != FormatVersion || metadata.Kind != "working-store")
        {
            throw new OfflineWorkingStoreException($"The directory '{directory}' holds an unsupported working store (format {metadata.FormatVersion}).");
        }

        var journalId = metadata.JournalId == Guid.Empty ? Guid.NewGuid() : metadata.JournalId;
        var store = new OfflineWorkingStore(directory, metadata.Name, seal, open, journalId, copySealed);
        if (metadata.JournalId == Guid.Empty)
        {
            store.WriteSealed(StoreMetadataPath, JsonSerializer.SerializeToUtf8Bytes(metadata with { JournalId = journalId }, Json));
        }

        return store;
    }

    /// <summary>Creates a plain (unsealed) working store from a snapshot, or opens the one already in the directory.</summary>
    public static Task<OfflineWorkingStore> CreateOrReuseAsync(
        IArchiveStorage snapshot, string directory, string name, CancellationToken cancellationToken = default) =>
        CreateOrReuseAsync(snapshot, directory, name, IdentitySeal, IdentityOpen, cancellationToken);

    /// <summary>
    /// Creates a working store from <paramref name="snapshot"/> (an archive or cache export) and copies its payload
    /// into <c>base/</c>, or reuses the store already in <paramref name="directory"/>. The source snapshot is only
    /// read, never modified.
    /// </summary>
    public static async Task<OfflineWorkingStore> CreateOrReuseAsync(
        IArchiveStorage snapshot,
        string directory,
        string name,
        Func<string, byte[], byte[]> seal,
        Func<string, byte[], CancellationToken, Task<byte[]>> open,
        CancellationToken cancellationToken = default,
        Func<string, string, byte[], byte[]>? copySealed = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (File.Exists(Path.Combine(directory, StoreMetadataPath)))
        {
            return await OpenAsync(directory, seal, open, cancellationToken, copySealed);
        }

        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
        {
            throw new OfflineWorkingStoreException($"The directory '{directory}' is not empty and holds no working store.");
        }

        Directory.CreateDirectory(directory);
        var store = new OfflineWorkingStore(directory, name, seal, open, Guid.NewGuid(), copySealed);
        var paths = await snapshot.ListAsync(string.Empty, cancellationToken);
        if (paths.Count == 0)
        {
            if (await snapshot.ReadAsync("manifest.json", cancellationToken) is null)
            {
                throw new OfflineWorkingStoreException("The snapshot has no manifest.json and cannot be listed.");
            }

            paths = ["manifest.json"];
        }

        byte[]? snapshotJournal = null;
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            var bytes = await snapshot.ReadAsync(path, cancellationToken);
            if (bytes is null)
            {
                continue;
            }

            if (path == SyncMetadata.JournalPath)
            {
                snapshotJournal = bytes;
                continue;
            }

            store.WriteSealed($"{BasePrefix}/{path}", bytes);
        }

        var journal = snapshotJournal is { Length: > 0 }
            ? SyncJournal.ToBytes(SyncJournal.Parse(snapshotJournal))
            : SyncJournal.ToBytes([]);
        store.WriteSealed(SyncMetadata.JournalPath, journal);
        var metadata = new StoreMetadata(FormatVersion, "working-store", name, DateTimeOffset.UtcNow, store.JournalId);
        store.WriteSealed(StoreMetadataPath, JsonSerializer.SerializeToUtf8Bytes(metadata, Json));
        return store;
    }

    /// <summary>
    /// Creates a working store with an empty base snapshot and an empty journal, or opens the one already there (#520:
    /// the phone profile cache starts empty and fills the cache through merges into <c>server-current/</c>).
    /// </summary>
    internal static async Task<OfflineWorkingStore> CreateEmptyAsync(
        string directory,
        string name,
        Func<string, byte[], byte[]> seal,
        Func<string, byte[], CancellationToken, Task<byte[]>> open,
        CancellationToken cancellationToken = default,
        Func<string, string, byte[], byte[]>? copySealed = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(Path.Combine(directory, StoreMetadataPath)))
        {
            return await OpenAsync(directory, seal, open, cancellationToken, copySealed);
        }

        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
        {
            throw new OfflineWorkingStoreException($"The directory '{directory}' is not empty and holds no working store.");
        }

        Directory.CreateDirectory(directory);
        var store = new OfflineWorkingStore(directory, name, seal, open, Guid.NewGuid(), copySealed);
        store.WriteSealed(SyncMetadata.JournalPath, SyncJournal.ToBytes([]));
        var metadata = new StoreMetadata(FormatVersion, "working-store", name, DateTimeOffset.UtcNow, store.JournalId);
        store.WriteSealed(StoreMetadataPath, JsonSerializer.SerializeToUtf8Bytes(metadata, Json));
        return store;
    }

    /// <summary>Reads the validated overlay journal.</summary>
    public async Task<IReadOnlyList<SyncJournalEntry>> ReadJournalAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return SyncJournal.Parse(await ReadSealedAsync(SyncMetadata.JournalPath, cancellationToken));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Appends one typed operation to the journal: assigns the next sequence, links it to the previous hash, signs it
    /// and writes the sealed file atomically. Returns the entry written.
    /// </summary>
    public async Task<SyncJournalEntry> AppendAsync<TPayload>(
        Guid idempotencyKey,
        SyncOperationKind operation,
        SyncJournalTarget target,
        SyncJournalBase? baseExpectations,
        TPayload payload,
        IReadOnlyList<long>? dependencies = null,
        DateTimeOffset? authoredAt = null,
        CancellationToken cancellationToken = default)
        where TPayload : notnull
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var existing = SyncJournal.Parse(await ReadSealedAsync(SyncMetadata.JournalPath, cancellationToken));
            var entry = SyncJournal.Next(existing, idempotencyKey, operation, target, baseExpectations, payload,
                dependencies, authoredAt);
            WriteSealed(SyncMetadata.JournalPath, SyncJournal.ToBytes([.. existing, entry]));
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Removes the applied entries from the overlay journal and rebuilds the remaining pending chain (ADR 1230
    /// slice 3), keeping the same journal id and leaving local blobs untouched. Returns the rebuilt journal.
    /// </summary>
    public async Task<IReadOnlyList<SyncJournalEntry>> CompactJournalAsync(
        IReadOnlyCollection<Guid> appliedIdempotencyKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appliedIdempotencyKeys);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var original = SyncJournal.Parse(await ReadSealedAsync(SyncMetadata.JournalPath, cancellationToken));
            var rebuilt = SyncJournal.Rebuild(original, appliedIdempotencyKeys);
            WriteSealed(SyncMetadata.JournalPath, SyncJournal.ToBytes(rebuilt));
            return rebuilt;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Discards pending journal entries (ADR 1230 slice 5): with <paramref name="cascadeDependants"/> every entry
    /// that depends on a removed one, transitively, is removed too; without it a surviving dependant keeps its place
    /// and simply loses the dependency link. Rebuilds the hash chain and returns the remaining journal.
    /// </summary>
    public async Task<IReadOnlyList<SyncJournalEntry>> DiscardEntriesAsync(
        IReadOnlyCollection<Guid> idempotencyKeys, bool cascadeDependants = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(idempotencyKeys);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var original = SyncJournal.Parse(await ReadSealedAsync(SyncMetadata.JournalPath, cancellationToken));
            var remove = idempotencyKeys.ToHashSet();
            var sequenceByKey = original.ToDictionary(e => e.IdempotencyKey, e => e.Sequence);
            foreach (var key in remove)
            {
                if (!sequenceByKey.ContainsKey(key))
                {
                    throw new SyncChainException($"The journal has no entry with idempotency key {key}.");
                }
            }

            if (cascadeDependants)
            {
                var removedSequences = remove.Select(key => sequenceByKey[key]).ToHashSet();
                bool added;
                do
                {
                    added = false;
                    foreach (var entry in original)
                    {
                        if (remove.Contains(entry.IdempotencyKey) || !entry.Dependencies.Any(removedSequences.Contains))
                        {
                            continue;
                        }

                        remove.Add(entry.IdempotencyKey);
                        removedSequences.Add(entry.Sequence);
                        added = true;
                    }
                }
                while (added);
            }

            var rebuilt = SyncJournal.Edit(original, remove);
            WriteSealed(SyncMetadata.JournalPath, SyncJournal.ToBytes(rebuilt));
            return rebuilt;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Rewrites the journal atomically (ADR 1230 slice 5): removes entries, replaces entries with fresh entries at
    /// their sequence position and appends additions, resolving dependencies by idempotency key and recomputing the
    /// chain. Returns the resulting journal.
    /// </summary>
    public async Task<IReadOnlyList<SyncJournalEntry>> EditJournalAsync(
        IReadOnlyCollection<Guid>? removeIdempotencyKeys = null,
        IReadOnlyDictionary<Guid, SyncJournalEditEntry>? replacements = null,
        IReadOnlyList<SyncJournalEditEntry>? additions = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var original = SyncJournal.Parse(await ReadSealedAsync(SyncMetadata.JournalPath, cancellationToken));
            var rebuilt = SyncJournal.Edit(original, removeIdempotencyKeys, replacements, additions);
            WriteSealed(SyncMetadata.JournalPath, SyncJournal.ToBytes(rebuilt));
            return rebuilt;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replaces one pending entry in place with a fresh idempotency key, keeping its sequence and (unless supplied)
    /// its dependencies, and recomputes the hash chain. Returns the new entry.
    /// </summary>
    public async Task<SyncJournalEntry> ReplaceEntryAsync<TPayload>(
        Guid idempotencyKey,
        Guid newIdempotencyKey,
        SyncOperationKind operation,
        SyncJournalTarget target,
        SyncJournalBase? baseExpectations,
        TPayload payload,
        IReadOnlyList<Guid>? dependencies = null,
        DateTimeOffset? authoredAt = null,
        CancellationToken cancellationToken = default)
        where TPayload : notnull
    {
        var replacement = SyncJournalEditEntry.Create(
            newIdempotencyKey, operation, target, baseExpectations, payload, dependencies, authoredAt);
        var journal = await EditJournalAsync(
            replacements: new Dictionary<Guid, SyncJournalEditEntry> { [idempotencyKey] = replacement },
            cancellationToken: cancellationToken);
        return journal.Single(e => e.IdempotencyKey == newIdempotencyKey);
    }

    /// <summary>Stores new local content under its lowercase SHA-256 and returns that name.</summary>
    public async Task<string> PutLocalBlobAsync(byte[] content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(FullPath($"{LocalBlobsPrefix}/{sha}")))
            {
                WriteSealed($"{LocalBlobsPrefix}/{sha}", content);
            }

            return sha;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads a local blob by hash, or null when the store holds none.</summary>
    public async Task<byte[]?> ReadLocalBlobAsync(string sha256, CancellationToken cancellationToken = default)
    {
        if (!IsSha256(sha256))
        {
            return null;
        }

        sha256 = sha256.ToLowerInvariant();
        var bytes = await ReadSealedAsync($"{LocalBlobsPrefix}/{sha256}", cancellationToken);
        if (bytes is not null && !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), sha256, StringComparison.Ordinal))
        {
            throw new OfflineWorkingStoreException($"The local blob '{sha256}' does not match its hash.");
        }

        return bytes;
    }

    /// <summary>
    /// Advances <c>base/</c> from a refreshed <c>server-current/</c> once the user enters editing and nothing is
    /// pending, so edits are made against the state they saw. Refuses while the journal holds entries.
    /// </summary>
    public async Task PromoteServerCurrentToBaseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var journal = SyncJournal.Parse(await ReadSealedAsync(SyncMetadata.JournalPath, cancellationToken));
            if (journal.Count > 0)
            {
                throw new OfflineWorkingStoreException("The server-current snapshot cannot replace the base while pending edits exist.");
            }

            if (!HasServerCurrent)
            {
                return;
            }

            var current = new DirectoryArchiveStorage(Path.Combine(_directory, ServerCurrentPrefix), OpenFor(ServerCurrentPrefix));
            var paths = await current.ListAsync(string.Empty, cancellationToken);
            var baseDirectory = Path.Combine(_directory, BasePrefix);
            if (Directory.Exists(baseDirectory))
            {
                Directory.Delete(baseDirectory, recursive: true);
            }

            Directory.CreateDirectory(baseDirectory);
            foreach (var path in paths)
            {
                if (path == SyncMetadata.JournalPath)
                {
                    continue;
                }

                if (await CopySealedAsync(ServerCurrentPrefix, BasePrefix, path, cancellationToken) is { } bytes)
                {
                    WriteRaw($"{BasePrefix}/{path}", bytes);
                }
            }

            var currentDirectory = Path.Combine(_directory, ServerCurrentPrefix);
            if (Directory.Exists(currentDirectory))
            {
                Directory.Delete(currentDirectory, recursive: true);
            }

            var advances = FullPath($"sync/{BaseAdvancesState}");
            if (File.Exists(advances))
            {
                File.Delete(advances);
            }

            Interlocked.Increment(ref _baseLayoutVersion);
            Interlocked.Increment(ref _baseAdvancesVersion);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a stale server-current snapshot after a sync advanced the base (the next refresh rebuilds it).</summary>
    public async Task ClearServerCurrentAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var currentDirectory = Path.Combine(_directory, ServerCurrentPrefix);
            if (Directory.Exists(currentDirectory))
            {
                Directory.Delete(currentDirectory, recursive: true);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Merges an opened export into <c>server-current/</c> (the lazy cache's snapshot semantics, ADR 0927), never
    /// changing <c>base/</c>, the journal or local blobs. The first refresh starts from a copy of the base snapshot.
    /// </summary>
    public async Task RefreshAsync(IArchiveStorage export, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(export);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!HasServerCurrent)
            {
                foreach (var path in await Base.ListAsync(string.Empty, cancellationToken))
                {
                    if (path == SyncMetadata.JournalPath)
                    {
                        continue;
                    }

                    if (await Base.ReadAsync(path, cancellationToken) is { } bytes)
                    {
                        WriteSealed($"{ServerCurrentPrefix}/{path}", bytes);
                    }
                }
            }

            var merger = await ArchiveMerger.OpenAsync(
                Path.Combine(_directory, ServerCurrentPrefix),
                _name,
                (path, bytes) => _seal($"{ServerCurrentPrefix}/{path}", bytes),
                (path, bytes, token) => _open($"{ServerCurrentPrefix}/{path}", bytes, token),
                cancellationToken);
            await merger.MergeAsync(export, cancellationToken);
            merger.Flush();
            merger.Prune();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The directory of the <c>server-current/</c> snapshot (the phone profile cache's active layout, #520).</summary>
    internal string ServerCurrentDirectory => Path.Combine(_directory, ServerCurrentPrefix);

    /// <summary>The directory of the sealed auxiliary state documents (<c>sync/</c>).</summary>
    internal string SyncDirectory => Path.Combine(_directory, "sync");

    /// <summary>
    /// Opens an <see cref="ArchiveMerger"/> over the <c>server-current/</c> snapshot, materialising it from
    /// <c>base/</c> first when no server-current snapshot exists yet (#520: the profile cache merges and removes
    /// documents directly through the merger, the same way <see cref="RefreshAsync"/> does for one export).
    /// </summary>
    internal async Task<ArchiveMerger> OpenServerCurrentMergerAsync(Guid? personalRoot, CancellationToken cancellationToken = default)
    {
        if (!HasServerCurrent)
        {
            foreach (var path in await Base.ListAsync(string.Empty, cancellationToken))
            {
                if (path == SyncMetadata.JournalPath)
                {
                    continue;
                }

                if (await CopySealedAsync(BasePrefix, ServerCurrentPrefix, path, cancellationToken) is { } bytes)
                {
                    WriteRaw($"{ServerCurrentPrefix}/{path}", bytes);
                }
            }

            Directory.CreateDirectory(ServerCurrentDirectory);
        }

        var merger = await ArchiveMerger.OpenAsync(
            ServerCurrentDirectory,
            _name,
            (path, bytes) => _seal($"{ServerCurrentPrefix}/{path}", bytes),
            (path, bytes, token) => _open($"{ServerCurrentPrefix}/{path}", bytes, token),
            cancellationToken);
        if (personalRoot is { } root)
        {
            merger.PersonalRoot = root;
        }

        return merger;
    }

    // ---- sync coordinator helpers (ADR 1230 client UI) ------------------------------------------------

    /// <summary>Reads one base-snapshot file (plaintext, through the readable base the host resolves).</summary>
    internal async Task<byte[]?> ReadBaseFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var storage = await ReadableBaseAsync(cancellationToken);
        return await storage.ReadAsync(path, cancellationToken);
    }

    /// <summary>Whether the base snapshot carries sealed parts (an export's sealed part or sealed module sections).</summary>
    internal async Task<bool> HasSealedBaseAsync(CancellationToken cancellationToken = default)
    {
        var sealedDirectory = Path.Combine(_directory, BasePrefix, "sealed");
        if (Directory.Exists(sealedDirectory) && Directory.EnumerateFiles(sealedDirectory, "*.p7m").Any())
        {
            return true;
        }

        var sectionsPath = FullPath($"{BasePrefix}/tree/module-sections.jsonl");
        if (!File.Exists(sectionsPath))
        {
            return false;
        }

        var bytes = await ReadSealedAsync($"{BasePrefix}/tree/module-sections.jsonl", cancellationToken);
        return bytes is not null && Array.Exists(
            System.Text.Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            line => IsSealedModuleSection(line));
    }

    private static bool IsSealedModuleSection(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            return json.RootElement.TryGetProperty("sealed", out var sealedEntry)
                && sealedEntry.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The base advances recorded after applied sync batches, in order (empty when none).</summary>
    internal async Task<IReadOnlyList<OfflineBaseAdvance>> ReadBaseAdvancesAsync(CancellationToken cancellationToken = default)
    {
        var bytes = await ReadSyncStateAsync(BaseAdvancesState, cancellationToken);
        return ParseBaseAdvances(bytes);
    }

    /// <summary>Appends applied sync batches to the base advance log (the sealed-base path: the export's sealed part is never rewritten).</summary>
    internal async Task AppendBaseAdvancesAsync(IReadOnlyList<OfflineBaseAdvance> advances, CancellationToken cancellationToken = default)
    {
        if (advances.Count == 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var all = new List<OfflineBaseAdvance>(ParseBaseAdvances(await ReadSyncStateCoreAsync(BaseAdvancesState, cancellationToken)));
            all.AddRange(advances);
            WriteSealed($"sync/{BaseAdvancesState}", JsonSerializer.SerializeToUtf8Bytes(all, SyncJson.Options));
        }
        finally
        {
            _gate.Release();
        }

        Interlocked.Increment(ref _baseAdvancesVersion);
    }

    private static IReadOnlyList<OfflineBaseAdvance> ParseBaseAdvances(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<OfflineBaseAdvance>>(bytes, SyncJson.Options) ?? [];
        }
        catch (JsonException exception)
        {
            throw new OfflineWorkingStoreException("The base advance log is not valid JSON.", exception);
        }
    }

    /// <summary>Writes one base-snapshot file after an applied sync entry (sealed and atomic).</summary>
    internal async Task WriteBaseFileAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            WriteSealed($"{BasePrefix}/{path}", bytes);
            Interlocked.Increment(ref _baseLayoutVersion);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Copies an applied local blob into the base snapshot's blobs so it stays readable after pruning.</summary>
    internal async Task WriteBaseBlobAsync(string sha256, byte[] bytes, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            WriteSealed($"{BasePrefix}/{LocalBlobsPrefix}/{sha256}", bytes);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes local blobs no journal entry or preserved base row needs any more (ADR 1230 lifecycle).</summary>
    internal async Task PruneLocalBlobsAsync(IReadOnlySet<string> keep, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = FullPath(LocalBlobsPrefix);
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(file);
                if (!keep.Contains(name))
                {
                    File.Delete(file);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads a sealed auxiliary sync document (the last sync report or a pending signed batch), or null.</summary>
    internal async Task<byte[]?> ReadSyncStateAsync(string name, CancellationToken cancellationToken = default)
    {
        RequireSyncStateName(name);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadSyncStateCoreAsync(name, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<byte[]?> ReadSyncStateCoreAsync(string name, CancellationToken cancellationToken)
    {
        var full = FullPath($"sync/{name}");
        if (!File.Exists(full))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(full, cancellationToken);
        return await _open($"sync/{name}", bytes, cancellationToken);
    }

    /// <summary>Writes a sealed auxiliary sync document atomically.</summary>
    internal async Task WriteSyncStateAsync(string name, byte[] bytes, CancellationToken cancellationToken = default)
    {
        RequireSyncStateName(name);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            WriteSealed($"sync/{name}", bytes);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task DeleteSyncStateAsync(string name, CancellationToken cancellationToken = default)
    {
        RequireSyncStateName(name);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var target = FullPath($"sync/{name}");
            if (File.Exists(target))
            {
                File.Delete(target);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void RequireSyncStateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || name is "." or "..")
        {
            throw new OfflineWorkingStoreException($"'{name}' is not a valid sync state document name.");
        }
    }

    private Func<string, byte[], CancellationToken, Task<byte[]>> OpenFor(string prefix) =>
        (path, bytes, cancellationToken) => _open($"{prefix}/{path}", bytes, cancellationToken);

    private static Task<byte[]> IdentityOpen(string path, byte[] bytes, CancellationToken cancellationToken) =>
        Task.FromResult(bytes);

    private static byte[] IdentitySeal(string path, byte[] bytes) => bytes;

    private async Task<byte[]?> ReadSealedAsync(string relativePath, CancellationToken cancellationToken)
    {
        var full = FullPath(relativePath);
        if (!File.Exists(full))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(full, cancellationToken);
        return await _open(relativePath, bytes, cancellationToken);
    }

    // Copies one sealed file between two store snapshots without opening it when the host can reseal it itself
    // (the phone's cache keeps document-mode content sealed to the user's certificates, so copying must not ask for
    // the card once per file).
    private async Task<byte[]?> CopySealedAsync(string fromPrefix, string toPrefix, string relativePath, CancellationToken cancellationToken)
    {
        var source = FullPath($"{fromPrefix}/{relativePath}");
        if (!File.Exists(source))
        {
            return null;
        }

        var raw = await File.ReadAllBytesAsync(source, cancellationToken);
        if (_copySealed is { } copy)
        {
            return copy($"{fromPrefix}/{relativePath}", $"{toPrefix}/{relativePath}", raw);
        }

        return _seal($"{toPrefix}/{relativePath}", await _open($"{fromPrefix}/{relativePath}", raw, cancellationToken));
    }

    private void WriteRaw(string relativePath, byte[] sealedBytes)
    {
        var target = FullPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(sealedBytes);
        }

        File.Move(temporary, target, overwrite: true);
    }

    private void WriteSealed(string relativePath, byte[] plaintext)
    {
        var target = FullPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(_seal(relativePath, plaintext));
        }

        File.Move(temporary, target, overwrite: true);
    }

    private string FullPath(string relativePath)
    {
        var root = Path.GetFullPath(_directory);
        var full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new OfflineWorkingStoreException($"The path '{relativePath}' leaves the working store.");
        }

        return full;
    }

    private static async Task<StoreMetadata?> ReadStoreMetadataAsync(
        string directory,
        Func<string, byte[], CancellationToken, Task<byte[]>> open,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, StoreMetadataPath);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            var opened = await open(StoreMetadataPath, bytes, cancellationToken);
            return JsonSerializer.Deserialize<StoreMetadata>(opened, Json)
                ?? throw new OfflineWorkingStoreException($"The working store metadata in '{directory}' is empty.");
        }
        catch (JsonException exception)
        {
            throw new OfflineWorkingStoreException($"The working store metadata in '{directory}' is not valid JSON.", exception);
        }
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(c => char.IsAsciiHexDigit(c));
}
