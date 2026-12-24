using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.Views;

namespace Alcifra.UiEndToEndTests;

// The desktop profile's offline-copy choices (ADR 1254): non-secret per-profile persistence, policy clamping, the
// effective bookkeeping policy, and the protection of chosen folders while opened documents evict least-recently-used.
[Collection(UiCollection.Name)]
public sealed class DesktopOfflineCacheChoicesTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-offline-choices-").FullName;
    private readonly string _previousRoot = LazyCacheStores.RootDirectory;
    private readonly string _previousChoices = DesktopOfflineChoicesStore.FilePath;
    private readonly X509Certificate2 _certificate = NewCertificate();
    private readonly List<OfflineLazyCache> _caches = [];

    public DesktopOfflineCacheChoicesTests()
    {
        LazyCacheStores.RootDirectory = Path.Combine(_directory, "lazy-caches");
        DesktopOfflineChoicesStore.FilePath = Path.Combine(_directory, "offline-choices.json");
    }

    public void Dispose()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        LazyCacheStores.RootDirectory = _previousRoot;
        DesktopOfflineChoicesStore.FilePath = _previousChoices;
        _certificate.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Choices_persist_per_profile_and_the_tenant_policy_clamps_them()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var folder = new ChosenFolder(Guid.NewGuid(), "https://api.test/folders/1", "Contracts");
        DesktopOfflineChoicesStore.Save(first, new OfflineChoices(Enabled: true, OpenedDocuments: false, ChosenFolders: true,
            Unlock: CacheUnlock.Document, Folders: [folder], SizeLimitMegabytes: 250));
        DesktopOfflineChoicesStore.Save(second, new OfflineChoices(Enabled: true, SizeLimitMegabytes: 1000));

        Assert.Equal(250, DesktopOfflineChoicesStore.For(first).SizeLimitMegabytes);
        Assert.Equal([folder], DesktopOfflineChoicesStore.For(first).Folders!);
        Assert.Equal(1000, DesktopOfflineChoicesStore.For(second).SizeLimitMegabytes);
        Assert.False(DesktopOfflineChoicesStore.For(Guid.NewGuid()).Enabled);

        var policy = new ProfileClient.OfflineCachePolicy(true, true, true, false,
            "Session", "RemoveWhenNewer", 15, CanEdit: false, Href: "x", ETag: null);
        var effective = DesktopOfflineCache.Effective(first, policy);
        Assert.False(effective.ChosenFolders);
        Assert.Equal(CacheUnlock.Session, effective.Unlock);
        Assert.False(effective.KeepUpdated);
        Assert.Equal(0, DesktopOfflineCache.PolicyFor(effective with { SizeLimitMegabytes = 0 }).MaxTotalBytes);
        Assert.Equal(250L * 1024 * 1024, DesktopOfflineCache.PolicyFor(effective).MaxTotalBytes);
        Assert.Null(DesktopOfflineCache.PolicyFor(effective).MaxAge);
    }

    [Theory]
    [InlineData(false, true, null, "MobOfflineNotAllowed")]
    [InlineData(true, false, null, "MobOfflineNeedsNewerInstallation")]
    [InlineData(true, true, "none", "MobOfflineNoKeys")]
    [InlineData(true, true, "licenceLapsed", "MobOfflineKeysUnavailable")]
    [InlineData(true, true, "ok", null)]
    public void The_dialog_names_why_an_offline_copy_cannot_be_kept(bool allowed, bool offered, string? certificates, string? expected)
    {
        var policy = new ProfileClient.OfflineCachePolicy(allowed, true, true, true, "UserChooses", "UserChooses", 15, false, "x", null);
        var set = offered
            ? certificates == "ok"
                ? new ProfileClient.ReaderCertificateSet("module", null, [new ProfileClient.ReaderCertificate("pem", "key", DateTimeOffset.UtcNow.AddYears(1), "thumb")])
                : new ProfileClient.ReaderCertificateSet("none", certificates, [])
            : null;
        Assert.Equal(expected, OfflineCacheSettingsDialog.Blocker(policy, set, offered)?.Key);
    }

    [Fact]
    public async Task Bookkeeping_protects_a_chosen_folder_and_evicts_opened_copies_least_recently_saved_first()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var chosen = await CreateCacheAsync("Contracts", OfflineLazyCacheOrigin.ChosenFolder, now.AddDays(-10));
        var older = await CreateCacheAsync("Old note", OfflineLazyCacheOrigin.OpenedDocument, now.AddDays(-2));
        var newer = await CreateCacheAsync("New note", OfflineLazyCacheOrigin.OpenedDocument, now.AddDays(-1));
        var chosenSize = OfflineLazyCacheBookkeeper.Measure(chosen.Directory).SizeBytes;
        var newerSize = OfflineLazyCacheBookkeeper.Measure(newer.Directory).SizeBytes;

        var policy = new OfflineLazyCachePolicy { MaxTotalBytes = chosenSize + newerSize, MaxAge = null };
        var report = await LazyCacheStores.BookkeepAsync(policy, now);

        Assert.True(Directory.Exists(chosen.Directory));
        Assert.False(Directory.Exists(older.Directory));
        Assert.True(Directory.Exists(newer.Directory));
        Assert.Contains(report.Removed, r => r.Directory == older.Directory && r.Reason == OfflineLazyCacheRemovalReason.OverSize);
        Assert.Contains(report.Kept, k => k.Directory == chosen.Directory && k.Reason == OfflineLazyCacheKeepReason.ChosenFolder);
        Assert.Contains(report.Kept, k => k.Directory == newer.Directory && k.Reason == OfflineLazyCacheKeepReason.WithinPolicy);

        // Age expiry does not take a chosen folder either.
        var aged = await CreateCacheAsync("Newer note", OfflineLazyCacheOrigin.OpenedDocument, now.AddDays(-30));
        var expired = await LazyCacheStores.BookkeepAsync(new OfflineLazyCachePolicy { MaxTotalBytes = 0, MaxAge = TimeSpan.FromDays(2) }, now);
        Assert.True(Directory.Exists(chosen.Directory));
        Assert.False(Directory.Exists(aged.Directory));
        Assert.Contains(expired.Removed, r => r.Directory == aged.Directory && r.Reason == OfflineLazyCacheRemovalReason.Expired);
    }

    [Fact]
    public async Task Lock_drops_the_key_of_every_cache_opened_in_the_session()
    {
        DesktopOfflineCache.LockAll();
        var first = await CreateCacheAsync("Opened note", OfflineLazyCacheOrigin.OpenedDocument, DateTimeOffset.UtcNow);
        var second = await CreateCacheAsync("Chosen folder", OfflineLazyCacheOrigin.ChosenFolder, DateTimeOffset.UtcNow);
        DesktopOfflineCache.Track(first.Cache);
        DesktopOfflineCache.Track(second.Cache);
        Assert.Equal(2, DesktopOfflineCache.LockAll());
        Assert.Equal(0, DesktopOfflineCache.LockAll());
    }

    private async Task<(string Directory, OfflineLazyCache Cache)> CreateCacheAsync(string anchorName, OfflineLazyCacheOrigin origin, DateTimeOffset savedAt)
    {
        var identity = new OfflineLazyCacheIdentity(
            "https://api.test", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), anchorName, anchorName, "me@example.com")
        { Origin = origin };
        var cache = await OfflineLazyCache.OpenOrCreateAsync(
            LazyCacheStores.RootDirectory, identity, new MinimalExport(), [_certificate], (_, _) => Task.FromResult(Array.Empty<byte>()));
        _caches.Add(cache);
        var metadataPath = Path.Combine(cache.Directory, "cache.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(metadataPath))!.AsObject();
        node["savedAt"] = JsonValue.Create(savedAt);
        node["origin"] = JsonValue.Create(origin switch
        {
            OfflineLazyCacheOrigin.ChosenFolder => "chosenFolder",
            OfflineLazyCacheOrigin.OpenedDocument => "openedDocument",
            _ => "workOffline",
        });
        await File.WriteAllTextAsync(metadataPath, node.ToJsonString());
        return (cache.Directory, cache);
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Desktop Offline Choices Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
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
