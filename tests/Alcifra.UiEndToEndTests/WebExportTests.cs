using System.IO.Compression;
using System.Net.Http.Json;
using Microsoft.Playwright;

namespace Alcifra.UiEndToEndTests;

// The web Repositories ribbon Export… action (ADR "Repository export"): the demo admin (a tenant admin) selects
// a repository, opens the export dialog, and downloads a .zip whose archive carries the manifest.
[Collection(UiCollection.Name)]
[Trait("Area", "ui-1")]
public class WebExportTests
{
    private readonly SelfHostedAppFixture _app;

    public WebExportTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task Exports_the_selected_repository_to_a_zip()
    {
        var page = await Ui.LoginAsync(_app);

        // Select the seeded repository in the tree so the ribbon Export… enables.
        await page.GetByText("Demo Repository").First.ClickAsync();

        // Ribbon Export… → the filter dialog (defaults: all versions) → the dialog Export triggers the download.
        await page.Locator(".wb-ribbon [aria-label^=\"Export\"]").First.ClickAsync();
        var dialog = page.Locator(".mud-dialog");
        await Assertions.Expect(dialog).ToBeVisibleAsync();

        var download = await page.RunAndWaitForDownloadAsync(async () =>
        {
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Export" }).ClickAsync();
        });

        Assert.EndsWith(".zip", download.SuggestedFilename);
        Assert.Contains("Demo Repository", download.SuggestedFilename);

        var path = await download.PathAsync();
        Assert.NotNull(path);
        using var archive = ZipFile.OpenRead(path!);
        Assert.NotNull(archive.GetEntry("manifest.json"));
        Assert.Contains(archive.Entries, e => e.FullName.StartsWith("blobs/"));
    }

    // Export reuses the Save archive picker and can export every shared repository in one archive (#3155): with
    // nothing selected the ribbon opens the picker unticked, Select all repositories ticks them all, and the
    // download's manifest lists several roots.
    [Fact]
    public async Task Exports_all_shared_repositories_from_the_picker()
    {
        using var http = new HttpClient { BaseAddress = new Uri(_app.BaseUrl) };
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await Ui.GetUserTokenAsync(_app.BaseUrl));
        await http.PostAsJsonAsync("/api/repositories", new { name = $"Export picker {Guid.NewGuid():N}" });

        var page = await Ui.LoginAsync(_app);

        await page.Locator(".wb-ribbon [aria-label^=\"Export\"]").First.ClickAsync();
        var dialog = page.Locator(".mud-dialog");
        await Assertions.Expect(dialog).ToBeVisibleAsync();

        await dialog.GetByRole(AriaRole.Button, new() { Name = "Select all repositories" }).ClickAsync();
        await Assertions.Expect(dialog.GetByText(new System.Text.RegularExpressions.Regex("selected"))).ToBeVisibleAsync();

        var download = await page.RunAndWaitForDownloadAsync(async () =>
        {
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Export", Exact = true }).ClickAsync();
        });

        var path = await download.PathAsync();
        Assert.NotNull(path);
        using var archive = ZipFile.OpenRead(path!);
        using var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open());
        var manifest = System.Text.Json.JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement;
        Assert.True(manifest.GetProperty("roots").GetArrayLength() >= 2);
    }
}
