using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Shared lazy-cache bookkeeping (ADR 1234, ADR 1245): size/age policy, eviction of expired and oldest caches, and
// reporting of removed and kept caches with their sizes. A cache with pending journal entries, a damaged directory
// and the cache being filled on demand are never deleted.
public sealed class OfflineLazyCacheBookkeeperTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lazy-bookkeeper-").FullName;
    private readonly X509Certificate2 _certificate = NewCertificate();
    private readonly List<OfflineLazyCache> _caches = [];

    public void Dispose()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        _certificate.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Expired_caches_are_evicted_while_pending_and_damaged_directories_stay()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var oldClean = await CreateCacheAsync("Old clean", now.AddDays(-40));
        var oldPending = await CreateCacheAsync("Old pending", now.AddDays(-50), pending: true);
        var fresh = await CreateCacheAsync("Fresh", now.AddDays(-1));
        var damaged = Directory.CreateDirectory(Path.Combine(_root, "damaged")).FullName;
        await File.WriteAllTextAsync(Path.Combine(damaged, "cache.json"), "not json");
        var bookkeeper = new OfflineLazyCacheBookkeeper(_root,
            new OfflineLazyCachePolicy { MaxTotalBytes = 0, MaxAge = TimeSpan.FromDays(30) });

        var report = await bookkeeper.BookkeepAsync(now);

        Assert.False(Directory.Exists(oldClean.Directory));
        Assert.True(Directory.Exists(oldPending.Directory));
        Assert.True(Directory.Exists(fresh.Directory));
        Assert.True(Directory.Exists(damaged));

        var removed = Assert.Single(report.Removed);
        Assert.Equal(oldClean.Directory, removed.Directory);
        Assert.Equal(OfflineLazyCacheRemovalReason.Expired, removed.Reason);
        Assert.Equal("Old clean", removed.Identity!.AnchorName);
        Assert.True(removed.SizeBytes > 0);

        Assert.Contains(report.Kept, k => k.Directory == oldPending.Directory
            && k.Reason == OfflineLazyCacheKeepReason.PendingJournal && k.SizeBytes > 0);
        Assert.Contains(report.Kept, k => k.Directory == fresh.Directory
            && k.Reason == OfflineLazyCacheKeepReason.WithinPolicy);
        Assert.Contains(report.Kept, k => k.Directory == damaged
            && k.Reason == OfflineLazyCacheKeepReason.Damaged && k.Identity is null);

        Assert.Equal(report.TotalBytesBefore - removed.SizeBytes, report.TotalBytesAfter);
        Assert.Equal(removed.SizeBytes, report.RemovedBytes);
        Assert.Equal(report.TotalBytesAfter, report.KeptBytes);
        Assert.True(report.RemovedAny);
        Assert.True(OfflineLazyCacheBookkeeper.HasPendingJournal(oldPending.Directory));
        Assert.False(OfflineLazyCacheBookkeeper.HasPendingJournal(fresh.Directory));
    }

    [Fact]
    public async Task Over_size_policy_evicts_the_oldest_eligible_caches_and_never_a_pending_one()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var oldestClean = await CreateCacheAsync("Copy A", now.AddDays(-10));
        var middleClean = await CreateCacheAsync("Copy B", now.AddDays(-5));
        var newestClean = await CreateCacheAsync("Copy C", now.AddDays(-1));
        var pending = await CreateCacheAsync("Copy D", now.AddDays(-20), pending: true);
        var (pendingSize, _) = OfflineLazyCacheBookkeeper.Measure(pending.Directory);
        var (newestSize, _) = OfflineLazyCacheBookkeeper.Measure(newestClean.Directory);
        var bookkeeper = new OfflineLazyCacheBookkeeper(_root,
            new OfflineLazyCachePolicy { MaxTotalBytes = newestSize + pendingSize, MaxAge = null });

        var report = await bookkeeper.BookkeepAsync(now);

        Assert.False(Directory.Exists(oldestClean.Directory));
        Assert.False(Directory.Exists(middleClean.Directory));
        Assert.True(Directory.Exists(newestClean.Directory));
        Assert.True(Directory.Exists(pending.Directory));
        Assert.Equal(2, report.Removed.Count);
        Assert.All(report.Removed, r => Assert.Equal(OfflineLazyCacheRemovalReason.OverSize, r.Reason));
        Assert.Equal([oldestClean.Directory, middleClean.Directory], report.Removed.Select(r => r.Directory));
        Assert.Contains(report.Kept, k => k.Directory == pending.Directory && k.Reason == OfflineLazyCacheKeepReason.PendingJournal);
        Assert.Contains(report.Kept, k => k.Directory == newestClean.Directory && k.Reason == OfflineLazyCacheKeepReason.WithinPolicy);
        Assert.True(report.TotalBytesAfter <= newestSize + pendingSize);
        Assert.Equal(report.TotalBytesBefore - report.RemovedBytes, report.TotalBytesAfter);
    }

    [Fact]
    public async Task Fill_report_measures_the_cache_and_protects_it_while_other_expired_caches_go()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var filled = await CreateCacheAsync("Filled", now.AddDays(-100));
        var other = await CreateCacheAsync("Other", now.AddDays(-100));
        var pending = await CreateCacheAsync("Pending", now.AddDays(-200), pending: true);
        var bookkeeper = new OfflineLazyCacheBookkeeper(_root,
            new OfflineLazyCachePolicy { MaxTotalBytes = 0, MaxAge = TimeSpan.FromDays(1) });

        var report = await bookkeeper.FillAsync(filled.Cache, now);

        Assert.Equal(filled.Cache.Identity, report.Identity);
        Assert.Equal(filled.Directory, report.Directory);
        Assert.True(report.SizeBytes > 0);
        Assert.True(report.FileCount > 0);
        Assert.True(report.Created);
        Assert.Equal(1, report.EvictedCount);
        Assert.True(report.EvictedBytes > 0);
        Assert.Contains(report.Bookkeeping.Removed, r => r.Directory == other.Directory
            && r.Reason == OfflineLazyCacheRemovalReason.Expired);
        Assert.Contains(report.Bookkeeping.Kept, k => k.Directory == filled.Directory
            && k.Reason == OfflineLazyCacheKeepReason.Protected);
        Assert.Contains(report.Bookkeeping.Kept, k => k.Directory == pending.Directory
            && k.Reason == OfflineLazyCacheKeepReason.PendingJournal);
        Assert.True(Directory.Exists(filled.Directory));
        Assert.False(Directory.Exists(other.Directory));
    }

    [Fact]
    public async Task Open_on_demand_reports_the_created_cache_and_runs_bookkeeping()
    {
        var now = DateTimeOffset.UtcNow;
        var identity = Identity("On demand");
        var bookkeeper = new OfflineLazyCacheBookkeeper(_root,
            new OfflineLazyCachePolicy { MaxTotalBytes = 0, MaxAge = TimeSpan.FromDays(30) });

        var (cache, report) = await bookkeeper.OpenOrCreateAsync(
            identity, new MinimalExport(), [_certificate], (_, _) => Task.FromResult(Array.Empty<byte>()));
        _caches.Add(cache);
        await SetSavedAtAsync(cache.Directory, now);

        Assert.True(cache.WasCreated);
        Assert.Equal(identity.AnchorName, report.Identity.AnchorName);
        Assert.True(report.SizeBytes > 0);
        Assert.True(report.FileCount > 0);
        Assert.True(report.Created);
        Assert.Contains(report.Bookkeeping.Kept, k => k.Directory == cache.Directory
            && k.Reason == OfflineLazyCacheKeepReason.Protected);
        Assert.Empty(report.Bookkeeping.Removed);
    }

    [Fact]
    public async Task Inspect_reports_sizes_dates_and_flags_and_unlimited_policy_removes_nothing()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var clean = await CreateCacheAsync("Clean", now.AddDays(-2));
        var pending = await CreateCacheAsync("Pending", now.AddDays(-1), pending: true);
        var damaged = Directory.CreateDirectory(Path.Combine(_root, "damaged")).FullName;
        await File.WriteAllTextAsync(Path.Combine(damaged, "broken.txt"), "x");

        var bookkeeper = new OfflineLazyCacheBookkeeper(_root, OfflineLazyCachePolicy.Default);
        var inspected = bookkeeper.Inspect();

        Assert.Equal(3, inspected.Count);
        var cleanInfo = Assert.Single(inspected, i => i.Directory == clean.Directory);
        Assert.True(cleanInfo.IsIntact);
        Assert.False(cleanInfo.HasPendingJournal);
        Assert.Equal("Clean", cleanInfo.Identity!.AnchorName);
        Assert.Equal(now.AddDays(-2), cleanInfo.SavedAt);
        Assert.Equal(OfflineLazyCacheBookkeeper.Measure(clean.Directory).SizeBytes, cleanInfo.SizeBytes);
        var pendingInfo = Assert.Single(inspected, i => i.Directory == pending.Directory);
        Assert.True(pendingInfo.IsIntact);
        Assert.True(pendingInfo.HasPendingJournal);
        var damagedInfo = Assert.Single(inspected, i => i.Directory == damaged);
        Assert.False(damagedInfo.IsIntact);
        Assert.Null(damagedInfo.Identity);

        var unlimited = await new OfflineLazyCacheBookkeeper(_root, OfflineLazyCachePolicy.Unlimited).BookkeepAsync(now);
        Assert.Empty(unlimited.Removed);
        Assert.True(Directory.Exists(clean.Directory));
        Assert.True(Directory.Exists(pending.Directory));
        Assert.True(Directory.Exists(damaged));
    }

    private async Task<(OfflineLazyCache Cache, string Directory)> CreateCacheAsync(string anchorName, DateTimeOffset savedAt, bool pending = false)
    {
        var identity = Identity(anchorName);
        var cache = await OfflineLazyCache.OpenOrCreateAsync(
            _root, identity, new MinimalExport(), [_certificate], (_, _) => Task.FromResult(Array.Empty<byte>()));
        _caches.Add(cache);
        if (pending)
        {
            await cache.Store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewFolder,
                new SyncJournalTarget(ParentId: Guid.NewGuid()), null, new NewFolderPayload("Pending folder"));
        }

        await SetSavedAtAsync(cache.Directory, savedAt);
        return (cache, cache.Directory);
    }

    private static OfflineLazyCacheIdentity Identity(string anchorName) =>
        new("https://api.test", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), anchorName, anchorName, "me@example.com");

    private static async Task SetSavedAtAsync(string directory, DateTimeOffset savedAt)
    {
        var path = Path.Combine(directory, "cache.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        node["savedAt"] = JsonValue.Create(savedAt);
        await File.WriteAllTextAsync(path, node.ToJsonString());
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Lazy Cache Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12, "t"), "t", X509KeyStorageFlags.Exportable);
    }

    private sealed class MinimalExport : IArchiveStorage
    {
        public Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>(path == "manifest.json" ? Encoding.UTF8.GetBytes("""{"formatVersion":2}""") : null);

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["manifest.json"]);
    }
}
