using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The size and age policy for the lazy caches kept on a device (ADR 1234, ADR 1245): expired caches are evicted
/// first, then the oldest caches are evicted until the total size fits <see cref="MaxTotalBytes"/>. A cache with
/// pending journal entries, a damaged directory and the cache being filled are never evicted.
/// </summary>
public sealed record OfflineLazyCachePolicy
{
    /// <summary>Total bytes all kept lazy caches may use; zero or less disables the size budget.</summary>
    public long MaxTotalBytes { get; init; } = 500L * 1024 * 1024;

    /// <summary>Caches whose saved-at is older than this are evicted; null or non-positive disables age expiry.</summary>
    public TimeSpan? MaxAge { get; init; } = TimeSpan.FromDays(30);

    /// <summary>The shipped policy: 500 MiB and 30 days (the phone's size limit defaults to 500 MB).</summary>
    public static OfflineLazyCachePolicy Default => new();

    /// <summary>A policy that never evicts anything.</summary>
    public static OfflineLazyCachePolicy Unlimited => new() { MaxTotalBytes = 0, MaxAge = null };
}

/// <summary>What one directory beneath a lazy-cache root holds, measured without opening its key (ADR 1235/1242).</summary>
public sealed record OfflineLazyCacheInfo(
    string Directory,
    OfflineLazyCacheIdentity? Identity,
    long SizeBytes,
    int FileCount,
    DateTimeOffset? SavedAt,
    bool IsIntact,
    bool HasPendingJournal)
{
    /// <summary>The anchor name when intact, else the directory name.</summary>
    public string Name => Identity?.AnchorName ?? Path.GetFileName(Directory);
}

/// <summary>Why bookkeeping removed one lazy cache.</summary>
public enum OfflineLazyCacheRemovalReason
{
    /// <summary>Its saved-at was older than the policy's maximum age.</summary>
    Expired,

    /// <summary>It was the oldest eligible cache evicted to fit the policy's size budget.</summary>
    OverSize,
}

/// <summary>Why bookkeeping kept one cache directory.</summary>
public enum OfflineLazyCacheKeepReason
{
    /// <summary>Intact, without pending edits, and within the size and age policy.</summary>
    WithinPolicy,

    /// <summary>Holds pending journal entries, which must never be discarded by cache bookkeeping.</summary>
    PendingJournal,

    /// <summary>The cache being opened or filled on demand is protected for this run.</summary>
    Protected,

    /// <summary>A folder the user chose to keep offline (ADR 1254): never evicted for size or age.</summary>
    ChosenFolder,

    /// <summary>The directory is not an intact cache (missing files or unreadable metadata) and is left alone.</summary>
    Damaged,

    /// <summary>The policy chose it, but deleting the directory failed (I/O or permissions).</summary>
    RemovalFailed,
}

/// <summary>One cache that bookkeeping removed, with its size and why.</summary>
public sealed record OfflineLazyCacheRemoval(
    string Directory,
    OfflineLazyCacheIdentity? Identity,
    long SizeBytes,
    OfflineLazyCacheRemovalReason Reason);

/// <summary>One cache directory that bookkeeping kept, with its size and why.</summary>
public sealed record OfflineLazyCacheRetention(
    string Directory,
    OfflineLazyCacheIdentity? Identity,
    long SizeBytes,
    OfflineLazyCacheKeepReason Reason);

/// <summary>The result of one bookkeeping pass: removed and kept caches with sizes, and the totals before and after.</summary>
public sealed record OfflineLazyCacheReport(
    long TotalBytesBefore,
    long TotalBytesAfter,
    IReadOnlyList<OfflineLazyCacheRemoval> Removed,
    IReadOnlyList<OfflineLazyCacheRetention> Kept)
{
    /// <summary>Total bytes freed by this pass.</summary>
    public long RemovedBytes => Removed.Sum(r => r.SizeBytes);

    /// <summary>Total bytes still held in kept cache directories after this pass.</summary>
    public long KeptBytes => Kept.Sum(k => k.SizeBytes);

    /// <summary>Whether this pass removed at least one cache directory.</summary>
    public bool RemovedAny => Removed.Count > 0;
}

/// <summary>The reporting result of an opportunistic fill on demand (creating or refreshing one lazy cache).</summary>
public sealed record OfflineLazyCacheFillReport(
    OfflineLazyCacheIdentity Identity,
    string Directory,
    long SizeBytes,
    int FileCount,
    bool Created,
    OfflineLazyCacheReport Bookkeeping)
{
    /// <summary>Number of other caches evicted while recording this fill.</summary>
    public int EvictedCount => Bookkeeping.Removed.Count;

    /// <summary>Bytes freed by evicting other caches while recording this fill.</summary>
    public long EvictedBytes => Bookkeeping.RemovedBytes;

    /// <summary>Number of caches kept after recording this fill.</summary>
    public int KeptCount => Bookkeeping.Kept.Count;

    /// <summary>Total bytes kept across the device's caches after recording this fill.</summary>
    public long KeptBytes => Bookkeeping.KeptBytes;
}

/// <summary>
/// Shared bookkeeping for the sealed lazy caches (ADR 1234, ADR 1235, ADR 1245): inspects the cache directories without
/// opening any key, applies the configured size and age policy (evicting expired caches and then the oldest caches
/// over the size budget) and reports every removed and kept cache with its size. A cache with pending journal entries,
/// a damaged directory and the cache being filled on demand are never deleted. The fill path reports the resulting
/// size, whether it created or refreshed the cache, and what the bookkeeping pass removed and kept.
/// </summary>
public sealed class OfflineLazyCacheBookkeeper
{
    private enum JournalState
    {
        Empty,
        Pending,
        Missing,
        Damaged,
    }

    private readonly string _rootDirectory;

    public OfflineLazyCacheBookkeeper(string rootDirectory, OfflineLazyCachePolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        Policy = policy ?? OfflineLazyCachePolicy.Default;
    }

    /// <summary>The directory whose immediate children are the device's lazy caches.</summary>
    public string RootDirectory => _rootDirectory;

    /// <summary>The size and age policy this bookkeeper applies.</summary>
    public OfflineLazyCachePolicy Policy { get; }

    /// <summary>Reports every directory beneath the root without changing anything, newest first.</summary>
    public IReadOnlyList<OfflineLazyCacheInfo> Inspect()
    {
        if (!Directory.Exists(_rootDirectory))
        {
            return [];
        }

        var found = new List<OfflineLazyCacheInfo>();
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(_rootDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogWarning(e, "Inspecting lazy caches in {Directory} failed", _rootDirectory);
            return [];
        }

        foreach (var directory in directories)
        {
            found.Add(InspectDirectory(directory));
        }

        return [.. found
            .OrderByDescending(c => c.SavedAt ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.Directory, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Applies the policy to the caches beneath the root: evicts expired intact caches without pending journal entries,
    /// then evicts the oldest eligible caches until the total size fits the budget, never touching a cache with pending
    /// journal entries, a damaged directory, or <paramref name="protectDirectory"/>. Returns what was removed and kept.
    /// </summary>
    public Task<OfflineLazyCacheReport> BookkeepAsync(
        DateTimeOffset? now = null,
        string? protectDirectory = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var protectedDirectory = protectDirectory is { Length: > 0 } path ? Path.GetFullPath(path) : null;
        return Task.FromResult(Bookkeep(now ?? DateTimeOffset.UtcNow, protectedDirectory, cancellationToken));
    }

    /// <summary>
    /// Reports an opportunistic fill on demand: measures the filled cache, runs the policy over the other caches while
    /// protecting the filled directory, and returns its size and the bookkeeping result.
    /// </summary>
    public Task<OfflineLazyCacheFillReport> FillAsync(
        OfflineLazyCache cache,
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        cancellationToken.ThrowIfCancellationRequested();
        var info = InspectDirectory(cache.Directory);
        var report = Bookkeep(now ?? DateTimeOffset.UtcNow, Path.GetFullPath(cache.Directory), cancellationToken);
        return Task.FromResult(new OfflineLazyCacheFillReport(
            cache.Identity,
            cache.Directory,
            info.SizeBytes,
            info.FileCount,
            cache.WasCreated,
            report));
    }

    /// <summary>
    /// Opens or creates a cache from an export (the on-demand fill) and immediately records its fill report and runs
    /// the bookkeeping policy protecting it.
    /// </summary>
    public async Task<(OfflineLazyCache Cache, OfflineLazyCacheFillReport Report)> OpenOrCreateAsync(
        OfflineLazyCacheIdentity identity,
        IArchiveStorage exportSnapshot,
        IReadOnlyList<X509Certificate2> readerCertificates,
        Func<byte[], CancellationToken, Task<byte[]>> openKeyEnvelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        var cache = await OfflineLazyCache.OpenOrCreateAsync(
            _rootDirectory, identity, exportSnapshot, readerCertificates, openKeyEnvelope, cancellationToken);
        var report = await FillAsync(cache, cancellationToken: cancellationToken);
        return (cache, report);
    }

    /// <summary>Whether an intact cache directory's sealed journal holds at least one entry (read without its key).</summary>
    public static bool HasPendingJournal(string cacheDirectory)
    {
        ArgumentNullException.ThrowIfNull(cacheDirectory);
        return ReadJournalState(cacheDirectory) == JournalState.Pending;
    }

    /// <summary>Measures the total bytes and file count of one cache directory.</summary>
    public static (long SizeBytes, int FileCount) Measure(string cacheDirectory)
    {
        ArgumentNullException.ThrowIfNull(cacheDirectory);
        return TryMeasure(cacheDirectory, out var size, out var files) ? (size, files) : (0, 0);
    }

    private OfflineLazyCacheReport Bookkeep(DateTimeOffset now, string? protectedDirectory, CancellationToken cancellationToken)
    {
        var inspected = Inspect();
        var totalBefore = inspected.Sum(c => c.SizeBytes);
        var removed = new List<OfflineLazyCacheRemoval>();
        var kept = new List<OfflineLazyCacheRetention>();
        var eligible = new List<OfflineLazyCacheInfo>();

        foreach (var info in inspected)
        {
            if (!info.IsIntact || info.Identity is null)
            {
                kept.Add(new OfflineLazyCacheRetention(info.Directory, info.Identity, info.SizeBytes, OfflineLazyCacheKeepReason.Damaged));
            }
            else if (info.HasPendingJournal)
            {
                kept.Add(new OfflineLazyCacheRetention(info.Directory, info.Identity, info.SizeBytes, OfflineLazyCacheKeepReason.PendingJournal));
            }
            else if (info.Identity.Origin == OfflineLazyCacheOrigin.ChosenFolder)
            {
                kept.Add(new OfflineLazyCacheRetention(info.Directory, info.Identity, info.SizeBytes, OfflineLazyCacheKeepReason.ChosenFolder));
            }
            else if (protectedDirectory is not null
                && string.Equals(Path.GetFullPath(info.Directory), protectedDirectory, StringComparison.Ordinal))
            {
                kept.Add(new OfflineLazyCacheRetention(info.Directory, info.Identity, info.SizeBytes, OfflineLazyCacheKeepReason.Protected));
            }
            else
            {
                eligible.Add(info);
            }
        }

        var remainingBytes = totalBefore;
        var expired = new List<OfflineLazyCacheInfo>();
        if (Policy.MaxAge is { } maxAge && maxAge > TimeSpan.Zero)
        {
            foreach (var info in eligible)
            {
                var savedAt = info.SavedAt ?? DateTimeOffset.MinValue;
                if (now - savedAt > maxAge)
                {
                    expired.Add(info);
                }
            }
        }

        var decidedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var info in expired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            decidedDirectories.Add(info.Directory);
            if (TryRemove(info, OfflineLazyCacheRemovalReason.Expired, removed, cancellationToken))
            {
                remainingBytes -= info.SizeBytes;
            }
            else
            {
                kept.Add(new OfflineLazyCacheRetention(info.Directory, info.Identity, info.SizeBytes, OfflineLazyCacheKeepReason.RemovalFailed));
            }
        }

        var candidates = eligible
            .Where(c => !decidedDirectories.Contains(c.Directory))
            .OrderBy(c => c.SavedAt ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .ThenBy(c => c.Directory, StringComparer.Ordinal)
            .ToList();
        if (Policy.MaxTotalBytes > 0)
        {
            foreach (var info in candidates)
            {
                if (remainingBytes <= Policy.MaxTotalBytes)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                decidedDirectories.Add(info.Directory);
                if (TryRemove(info, OfflineLazyCacheRemovalReason.OverSize, removed, cancellationToken))
                {
                    remainingBytes -= info.SizeBytes;
                }
                else
                {
                    kept.Add(new OfflineLazyCacheRetention(info.Directory, info.Identity, info.SizeBytes, OfflineLazyCacheKeepReason.RemovalFailed));
                }
            }
        }

        kept.AddRange(candidates
            .Where(c => !decidedDirectories.Contains(c.Directory))
            .Select(c => new OfflineLazyCacheRetention(c.Directory, c.Identity, c.SizeBytes, OfflineLazyCacheKeepReason.WithinPolicy)));
        kept.Sort((a, b) =>
        {
            var savedCompare = (b.Identity?.SavedAt ?? DateTimeOffset.MinValue).CompareTo(a.Identity?.SavedAt ?? DateTimeOffset.MinValue);
            return savedCompare != 0 ? savedCompare : string.CompareOrdinal(a.Directory, b.Directory);
        });

        return new OfflineLazyCacheReport(totalBefore, totalBefore - removed.Sum(r => r.SizeBytes), removed, kept);
    }

    private static bool TryRemove(
        OfflineLazyCacheInfo info,
        OfflineLazyCacheRemovalReason reason,
        List<OfflineLazyCacheRemoval> removed,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(info.Directory))
            {
                Directory.Delete(info.Directory, recursive: true);
            }

            removed.Add(new OfflineLazyCacheRemoval(info.Directory, info.Identity, info.SizeBytes, reason));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogWarning(e, "Evicting lazy cache {Directory} failed", info.Directory);
            return false;
        }
    }

    private static OfflineLazyCacheInfo InspectDirectory(string directory)
    {
        if (!TryMeasure(directory, out var size, out var fileCount))
        {
            return new OfflineLazyCacheInfo(directory, null, 0, 0, null, false, false);
        }

        var metadataPath = Path.Combine(directory, OfflineLazyCache.MetadataFile);
        var storeMetadataPath = Path.Combine(directory, OfflineLazyCache.StoreFolder, "store.json");
        if (!File.Exists(metadataPath)
            || !File.Exists(Path.Combine(directory, OfflineLazyCache.KeyFile))
            || !File.Exists(Path.Combine(directory, OfflineLazyCache.PublicKeyFile))
            || !File.Exists(storeMetadataPath))
        {
            return new OfflineLazyCacheInfo(directory, null, size, fileCount, null, false, false);
        }

        OfflineLazyCacheIdentity? identity;
        try
        {
            identity = JsonSerializer.Deserialize<OfflineLazyCacheIdentity>(File.ReadAllBytes(metadataPath), SyncJson.Options);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new OfflineLazyCacheInfo(directory, null, size, fileCount, null, false, false);
        }

        if (identity is null)
        {
            return new OfflineLazyCacheInfo(directory, null, size, fileCount, null, false, false);
        }

        var journal = ReadJournalState(directory);
        var journalIntact = journal is JournalState.Empty or JournalState.Pending;
        DateTimeOffset? savedAt = identity.SavedAt;
        if (savedAt is null)
        {
            try
            {
                savedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(metadataPath), TimeSpan.Zero);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                savedAt = null;
            }
        }

        return new OfflineLazyCacheInfo(directory, identity, size, fileCount, savedAt, journalIntact, journal == JournalState.Pending);
    }

    private static JournalState ReadJournalState(string cacheDirectory)
    {
        var path = Path.Combine(cacheDirectory, OfflineLazyCache.StoreFolder, "sync", "journal.jsonl");
        if (!File.Exists(path))
        {
            return JournalState.Missing;
        }

        long length;
        int first;
        try
        {
            var info = new FileInfo(path);
            length = info.Length;
            if (length == 0)
            {
                return JournalState.Empty;
            }

            using var stream = info.OpenRead();
            first = stream.ReadByte();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return JournalState.Damaged;
        }

        if (first == OfflineStoreCrypto.ToStoreKey)
        {
            if (length < OfflineStoreCrypto.SealedOverhead)
            {
                return JournalState.Damaged;
            }

            return length == OfflineStoreCrypto.SealedOverhead ? JournalState.Empty : JournalState.Pending;
        }

        // A plain (unsealed) store's journal is JSON lines: any bytes are entries.
        return JournalState.Pending;
    }

    private static bool TryMeasure(string directory, out long sizeBytes, out int fileCount)
    {
        sizeBytes = 0;
        fileCount = 0;
        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    sizeBytes += new FileInfo(file).Length;
                    fileCount++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void LogWarning(Exception exception, string template, params object?[] values) =>
        ApiClientSettings.Logger.LogWarning(exception, template, values);
}
