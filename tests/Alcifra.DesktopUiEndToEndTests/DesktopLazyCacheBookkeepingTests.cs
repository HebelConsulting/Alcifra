using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Presentation;

namespace Alcifra.UiEndToEndTests;

// Desktop binding of the shared lazy-cache bookkeeping (ADR 1245): LazyCacheStores applies the policy on list and
// on-demand fill, reports the removed/kept caches and sizes, and the logon picker sees the kept copies with their
// sizes and saved-at. In the UI collection: writes LazyCacheStores.RootDirectory and LazyCacheStores.Policy.
[Collection(UiCollection.Name)]
public sealed class DesktopLazyCacheBookkeepingTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-lazy-bookkeeper-").FullName;
    private readonly string _root = LazyCacheStores.RootDirectory;
    private readonly OfflineLazyCachePolicy _policy = LazyCacheStores.Policy;
    private readonly X509Certificate2 _certificate = NewCertificate();
    private readonly List<OfflineLazyCache> _caches = [];

    public DesktopLazyCacheBookkeepingTests()
    {
        LazyCacheStores.RootDirectory = _directory;
    }

    public void Dispose()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        LazyCacheStores.RootDirectory = _root;
        LazyCacheStores.Policy = _policy;
        _certificate.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Bookkeeping_evicts_expired_copies_and_a_fill_reports_sizes_and_kept_removed()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var old = await CreateCacheAsync("Old copy", now.AddDays(-10));
        var fresh = await CreateCacheAsync("Fresh copy", now.AddDays(-1));
        LazyCacheStores.Policy = new OfflineLazyCachePolicy { MaxTotalBytes = 0, MaxAge = TimeSpan.FromDays(2) };

        var report = await LazyCacheStores.BookkeepAsync(now);

        Assert.False(Directory.Exists(old.Directory));
        Assert.True(Directory.Exists(fresh.Directory));
        var removed = Assert.Single(report.Removed);
        Assert.Equal(old.Directory, removed.Directory);
        Assert.Equal(OfflineLazyCacheRemovalReason.Expired, removed.Reason);
        Assert.True(report.RemovedBytes > 0);
        Assert.Contains(report.Kept, k => k.Directory == fresh.Directory
            && k.Reason == OfflineLazyCacheKeepReason.WithinPolicy);

        var inspected = LazyCacheStores.Inspect();
        var info = Assert.Single(inspected, i => i.Directory == fresh.Directory);
        Assert.True(info.IsIntact);
        Assert.True(info.SizeBytes > 0);
        Assert.Equal(now.AddDays(-1), info.SavedAt);
        var listed = Assert.Single(LazyCacheStores.List());
        Assert.Equal("Fresh copy", listed.AnchorName);
        Assert.True(info.SizeBytes > 0);

        var fill = await LazyCacheStores.ReportFillAsync(fresh.Cache);
        Assert.Equal("Fresh copy", fill.Identity.AnchorName);
        Assert.True(fill.SizeBytes > 0);
        Assert.True(fill.FileCount > 0);
        Assert.True(fill.Created);
        Assert.Contains(fill.Bookkeeping.Kept, k => k.Directory == fresh.Directory
            && k.Reason == OfflineLazyCacheKeepReason.Protected);

        var fillSummary = OfflineCacheCopyText.FillSummary(fill);
        Assert.Contains("Fresh copy", fillSummary, StringComparison.Ordinal);
        Assert.Contains(HumanFileSize.Format(fill.SizeBytes), fillSummary, StringComparison.Ordinal);
        var pickerStatus = OfflineCacheCopyText.PickerStatus(inspected.Count(i => i.IsIntact), info.SizeBytes, report);
        Assert.Contains("1", pickerStatus, StringComparison.Ordinal);
        Assert.Contains(HumanFileSize.Format(report.RemovedBytes), pickerStatus, StringComparison.Ordinal);
        Assert.Equal(1, fill.KeptCount);
        Assert.True(fill.Bookkeeping.TotalBytesAfter <= fill.Bookkeeping.TotalBytesBefore);

        var pickerItem = new OfflineCachePickerItem(info);
        Assert.Equal("Fresh copy", pickerItem.AnchorName);
        Assert.Equal("https://api.test", pickerItem.ApiRoot);
        Assert.Equal("me@example.com", pickerItem.CallerEmail);
        Assert.Equal(HumanFileSize.Format(info.SizeBytes), pickerItem.SizeText);
        Assert.True(pickerItem.SavedText.Length > 0);
        Assert.False(pickerItem.HasPendingJournal);
        Assert.Equal(string.Empty, pickerItem.PendingText);
    }

    private async Task<(OfflineLazyCache Cache, string Directory)> CreateCacheAsync(string anchorName, DateTimeOffset savedAt)
    {
        var identity = new OfflineLazyCacheIdentity(
            "https://api.test", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), anchorName, anchorName, "me@example.com");
        var cache = await OfflineLazyCache.OpenOrCreateAsync(
            _directory, identity, new MinimalExport(), [_certificate], (_, _) => Task.FromResult(Array.Empty<byte>()));
        _caches.Add(cache);
        var metadataPath = Path.Combine(cache.Directory, "cache.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(metadataPath))!.AsObject();
        node["savedAt"] = JsonValue.Create(savedAt);
        await File.WriteAllTextAsync(metadataPath, node.ToJsonString());
        return (cache, cache.Directory);
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Desktop Lazy Cache Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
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
