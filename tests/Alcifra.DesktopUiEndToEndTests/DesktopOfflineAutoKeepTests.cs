using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;

namespace Alcifra.UiEndToEndTests;

// Desktop automatic keeping (ADR 1254): an opened document is kept as a sealed OpenedDocument lazy cache and a chosen
// folder as a protected ChosenFolder cache, against the real API and the profile's choices.
[Collection(UiCollection.Name)]
public sealed class DesktopOfflineAutoKeepTests : IDisposable
{
    private readonly SelfHostedAppFixture _app;
    private readonly string _previousBaseUrl = DesktopClientOptions.ApiBaseUrl;
    private readonly Func<X509Certificate2Collection> _previousKeys = EnvelopeOpener.Keys;
    private readonly string _previousLazyRoot = LazyCacheStores.RootDirectory;
    private readonly string _previousChoices = DesktopOfflineChoicesStore.FilePath;
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-auto-keep-").FullName;

    public DesktopOfflineAutoKeepTests(SelfHostedAppFixture app) => _app = app;

    public void Dispose()
    {
        DesktopClientOptions.ApiBaseUrl = _previousBaseUrl;
        EnvelopeOpener.Keys = _previousKeys;
        LazyCacheStores.RootDirectory = _previousLazyRoot;
        DesktopOfflineChoicesStore.FilePath = _previousChoices;
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Opened_documents_and_chosen_folders_are_kept_as_sealed_lazy_caches_with_their_origin()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        LazyCacheStores.RootDirectory = Path.Combine(_directory, "lazy-caches");
        DesktopOfflineChoicesStore.FilePath = Path.Combine(_directory, "offline-choices.json");

        var token = await Ui.GetUserTokenAsync(_app.BaseUrl);
        using var http = new HttpClient { BaseAddress = new Uri(_app.BaseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var label = $"Desktop auto-keep {Guid.NewGuid():N}"[..27];
        var enrolment = await Alcifra.TestSupport.TestKeyEnrolment.EnrolKeyAsync(http, SelfHostedAppFixture.AdminEmail, label);
        await using var restoreCertificateSettings = enrolment.Restore;
        EnvelopeOpener.Keys = () => new X509Certificate2Collection { enrolment.Key };

        var api = new AlcifraApiClient(token);
        try
        {
            var repoName = $"Auto keep {Guid.NewGuid():N}";
            await api.Documents.CreateRepositoryAsync(repoName);
            var repo = (await api.Documents.GetRepositoriesAsync()).Single(r => r.Name == repoName);
            var documentStem = $"Road note {Guid.NewGuid():N}";
            await api.Documents.UploadFileAsync(repo.Href("children"), $"{documentStem}.txt", Encoding.UTF8.GetBytes("road note"), allowDuplicate: true);
            var document = (await api.Documents.GetChildrenAsync(repo.Href("children")))
                .Single(n => n.Name.StartsWith(documentStem, StringComparison.Ordinal));

            var profileId = Guid.NewGuid();
            var folder = new ChosenFolder(repo.Id, repo.Href("document"), repoName);
            DesktopOfflineChoicesStore.Save(profileId, new OfflineChoices(
                Enabled: true, OpenedDocuments: true, ChosenFolders: true, Folders: [folder], SizeLimitMegabytes: 500));

            Assert.True(await DesktopOfflineCache.KeepOpenedDocumentAsync(api, profileId, SelfHostedAppFixture.AdminEmail,
                document.Id, document.Name, document.Links, policy: null));
            var documentCache = Assert.Single(LazyCacheStores.List(), c => c.AnchorId == document.Id);
            Assert.Equal(OfflineLazyCacheOrigin.OpenedDocument, documentCache.Origin);
            var opened = await LazyCacheStores.OpenExistingAsync(documentCache);
            Assert.NotNull(opened);
            try
            {
                var snapshot = await opened!.OpenSnapshotAsync();
                Assert.Contains(snapshot.AllDocuments(), d => d.Name.StartsWith(documentStem, StringComparison.Ordinal));
            }
            finally
            {
                opened?.Dispose();
            }

            Assert.True(await DesktopOfflineCache.KeepChosenFolderAsync(api, profileId, SelfHostedAppFixture.AdminEmail, folder, policy: null));
            var folderCache = Assert.Single(LazyCacheStores.List(), c => c.AnchorId == repo.Id);
            Assert.Equal(OfflineLazyCacheOrigin.ChosenFolder, folderCache.Origin);
        }
        finally
        {
            // The enrolled key is shared-tenant state (ADR 0884): revoke it so the two-key limit is free for the next test.
            if ((await api.EnrolledCertificates.GetMineAsync()).FirstOrDefault(k => k.Label == label) is { RevokeHref: { } revoke })
            {
                await api.EnrolledCertificates.RevokeAsync(revoke, "replaced", null);
            }

            foreach (var info in LazyCacheStores.Inspect())
            {
                if (Directory.Exists(info.Directory))
                {
                    Directory.Delete(info.Directory, recursive: true);
                }
            }
        }
    }
}
