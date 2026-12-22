using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// Live-workbench Work offline (ADR 1234) through the real API: a live folder's offlineExport is streamed into the
// sealed shared OfflineLazyCache for the signed-in person and anchor, and the offline window receives that cache.
[Collection(UiCollection.Name)]
public class DesktopWorkOfflineTests : IDisposable
{
    private readonly SelfHostedAppFixture _app;
    private readonly string _previousBaseUrl = DesktopClientOptions.ApiBaseUrl;
    private readonly Func<X509Certificate2Collection> _previousKeys = EnvelopeOpener.Keys;
    private readonly string _previousLazyRoot = LazyCacheStores.RootDirectory;
    private readonly string? _previousLayout = LayoutSettingsStore.PathOverride;
    private readonly string _previousSyncSettings = OfflineSyncDeviceSettingsFile.FilePath;
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-work-offline-").FullName;

    public DesktopWorkOfflineTests(SelfHostedAppFixture app) => _app = app;

    public void Dispose()
    {
        DesktopClientOptions.ApiBaseUrl = _previousBaseUrl;
        EnvelopeOpener.Keys = _previousKeys;
        LazyCacheStores.RootDirectory = _previousLazyRoot;
        LayoutSettingsStore.PathOverride = _previousLayout;
        OfflineSyncDeviceSettingsFile.FilePath = _previousSyncSettings;
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Work_offline_keeps_the_open_folder_in_a_sealed_lazy_cache()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        LazyCacheStores.RootDirectory = Path.Combine(_directory, "lazy-caches");
        LayoutSettingsStore.PathOverride = Path.Combine(_directory, "desktop-layout.json");
        OfflineSyncDeviceSettingsFile.FilePath = Path.Combine(_directory, "offline-sync-settings.json");

        var token = await Ui.GetUserTokenAsync(_app.BaseUrl);
        using var http = new HttpClient { BaseAddress = new Uri(_app.BaseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var label = $"Desktop offline {Guid.NewGuid():N}"[..21];
        var enrolment = await Alcifra.TestSupport.TestKeyEnrolment.EnrolKeyAsync(http, SelfHostedAppFixture.AdminEmail, label);
        await using var restoreCertificateSettings = enrolment.Restore;
        EnvelopeOpener.Keys = () => new X509Certificate2Collection { enrolment.Key };

        var api = new AlcifraApiClient(token);
        var repoName = $"Work offline {Guid.NewGuid():N}";
        await api.Documents.CreateRepositoryAsync(repoName);
        var repo = (await api.Documents.GetRepositoriesAsync()).Single(r => r.Name == repoName);
        var documentStem = $"Road note {Guid.NewGuid():N}";
        await api.Documents.UploadFileAsync(repo.Href("children"), $"{documentStem}.txt", Encoding.UTF8.GetBytes("road note"), allowDuplicate: true);

        var vm = new MainWindowViewModel();
        await vm.InitializeSessionAsync(api, SelfHostedAppFixture.AdminEmail);
        await vm.OpenFolderAsync(repo.Href("document"));
        Assert.True(vm.ShowWorkOffline);
        Assert.True(vm.CanWorkOffline);

        OfflineLazyCache? opened = null;
        vm.OpenOfflineCacheWindow = cache => opened = cache;
        await vm.WorkOfflineCommand.ExecuteAsync(null);
        Assert.NotNull(opened);
        Assert.Contains(repoName, vm.Status, StringComparison.Ordinal);
        try
        {
            Assert.Equal(repo.Id, opened!.Identity.AnchorId);
            Assert.Equal(repoName, opened.Identity.AnchorName);
            Assert.Empty(await opened.Store.ReadJournalAsync());
            var archive = await opened.OpenSnapshotAsync();
            Assert.Contains(archive.AllDocuments(), d => d.Name.StartsWith(documentStem, StringComparison.Ordinal));

            var listed = Assert.Single(LazyCacheStores.List(), c => c.AnchorId == repo.Id);
            var reopened = await LazyCacheStores.OpenExistingAsync(listed);
            Assert.NotNull(reopened);
            Assert.Equal(repo.Id, reopened!.Identity.AnchorId);
            reopened.Dispose();
        }
        finally
        {
            opened?.Dispose();
        }
    }
}
