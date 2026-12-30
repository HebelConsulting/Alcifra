using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.UiEndToEndTests;

// Owner, 2026-12-30: once a Sealed document's content is decrypted in the desktop workbench, a manager re-seals it
// automatically when its stored envelope no longer matches its declared audience (a member enrolled a new key). Only
// a manager may re-seal it (ADR 0983); the content is sealed to the audience's current certificates without an
// audience edit, and the inspection reports the gap closed.
[Collection(UiCollection.Name)]
public sealed class DesktopSealedResealTests : IDisposable
{
    private readonly SelfHostedAppFixture _app;
    private readonly string _previousBaseUrl = DesktopClientOptions.ApiBaseUrl;
    private readonly Func<X509Certificate2Collection> _previousKeys = EnvelopeOpener.Keys;
    private readonly IReadOnlyList<EnvelopeOpener.Opener> _openers = EnvelopeOpener.Openers;
    private readonly Func<CancellationToken, Task<EnrolledKeysAnswer>> _previousSignedIn = EnvelopeOpener.SignedIn;
    private readonly Func<IReadOnlyList<X509Certificate2>> _previousCards = EnvelopeOpener.CardCertificatesSeen;
    private readonly Func<bool> _previousDeclined = EnvelopeOpener.PromptDeclined;

    public DesktopSealedResealTests(SelfHostedAppFixture app) => _app = app;

    public void Dispose()
    {
        DesktopClientOptions.ApiBaseUrl = _previousBaseUrl;
        EnvelopeOpener.Keys = _previousKeys;
        EnvelopeOpener.Openers = _openers;
        EnvelopeOpener.SignedIn = _previousSignedIn;
        EnvelopeOpener.CardCertificatesSeen = _previousCards;
        EnvelopeOpener.PromptDeclined = _previousDeclined;
    }

    [Fact]
    public async Task Opening_a_stale_sealed_document_re_seals_it_automatically()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        var token = await Ui.GetUserTokenAsync(_app.BaseUrl);
        using var http = new HttpClient { BaseAddress = new Uri(_app.BaseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var (restoreA, keyA) = await Alcifra.TestSupport.TestKeyEnrolment.EnrolKeyAsync(
            http, SelfHostedAppFixture.AdminEmail, $"Sealed key {Guid.NewGuid():N}"[..17]);
        await using var _ = restoreA;

        var repoName = $"Sealed reseal {Guid.NewGuid():N}";
        var api = new AlcifraApiClient(token);
        await api.Documents.CreateRepositoryAsync(repoName);
        var repo = (await api.Documents.GetRepositoriesAsync()).Single(r => r.Name == repoName);
        var documentName = $"Board pack {Guid.NewGuid():N}";
        var documentId = await api.Documents.CreateSealedDocumentAsync(
            repo.Href("children"), documentName, "minutes"u8.ToArray(), "text/plain", "minutes.txt", []);

        // A second certificate enrolled for the reader: the declared audience's certificates no longer equal the
        // envelope's recipients, so the document needs a re-seal before the new key can open it.
        var (restoreB, _) = await Alcifra.TestSupport.TestKeyEnrolment.EnrolKeyAsync(
            http, SelfHostedAppFixture.AdminEmail, $"Sealed key {Guid.NewGuid():N}"[..17]);
        await using var __ = restoreB;

        var links = Links(await GetJsonAsync(http, $"/api/documents/{documentId}"));
        Assert.False((await GetJsonAsync(http, links["seal-inspection"])).GetProperty("audience").GetProperty("matches").GetBoolean());

        EnvelopeOpener.Keys = () => new X509Certificate2Collection(keyA);
        EnvelopeOpener.Openers = EnvelopeOpener.SoftwareOpeners;
        EnvelopeOpener.CardCertificatesSeen = () => [];
        EnvelopeOpener.PromptDeclined = () => false;

        var session = new AlcifraApiClient(token);
        var vm = new MainWindowViewModel();
        await vm.InitializeSessionAsync(session, SelfHostedAppFixture.AdminEmail);
        await vm.OpenFolderAsync(repo.Href("document"));

        var node = vm.Items.Single(i => i.Id == documentId);
        vm.SelectedItem = node;

        // The preview decrypts with keyA, the automatic re-seal files version 2 and the status says so.
        await WaitForAsync(() => vm.Status == Strings.Get("SealResealed"));
        var after = await GetJsonAsync(http, links["seal-inspection"]);
        Assert.True(after.GetProperty("audience").GetProperty("matches").GetBoolean());
        Assert.Equal(2, (await GetJsonAsync(http, $"/api/documents/{documentId}/versions")).GetProperty("versions").GetArrayLength());
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string href)
    {
        using var response = await http.GetAsync(href);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static Dictionary<string, string> Links(JsonElement resource) =>
        resource.GetProperty("links").EnumerateArray()
            .GroupBy(l => l.GetProperty("rel").GetString()!)
            .ToDictionary(g => g.Key, g => g.First().GetProperty("href").GetString()!);

    private static async Task WaitForAsync(Func<bool> condition, int seconds = 25)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException($"Timed out after {seconds}s waiting for the condition.");
    }
}
