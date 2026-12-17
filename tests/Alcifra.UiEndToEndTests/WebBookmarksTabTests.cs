using System.Net.Http.Headers;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Bookmarks;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Alcifra.UiEndToEndTests;

// The web Bookmarks tab (#2081), the web twin of the desktop view (#2080): the files the caller can read, the
// selected file's nested bookmarks, and a web bookmark as a link opening in a new tab.
[Collection(UiCollection.Name)]
[Trait("Area", "ui-1")]
public class WebBookmarksTabTests
{
    private readonly SelfHostedAppFixture _app;

    public WebBookmarksTabTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task The_tab_lists_the_bookmark_files_and_their_bookmarks()
    {
        using var http = new HttpClient { BaseAddress = new Uri(_app.BaseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await Ui.GetUserTokenAsync(_app.BaseUrl));
        var remote = new BookmarksClient(ApiCore.Over(http));
        var personal = (await BookmarkSync.FilesAsync(remote, default)).Single(f => f.IsPersonal);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var folderTitle = $"Work {suffix}";
        var title = $"Docs {suffix}";
        var url = $"https://example.test/docs/{suffix}";
        await BookmarkSync.RunAsync(remote, personal.Id, @base: null,
        [
            new BookmarkNode($"f-{suffix}", folderTitle, null, [new BookmarkNode($"b-{suffix}", title, url)]),
        ], default);

        var page = await Ui.LoginAsync(_app);
        await page.Locator(".wb-tab[aria-label='Bookmarks']").First.ClickAsync();

        await Expect(page.Locator("[data-testid='bookmark-file']").First).ToBeVisibleAsync();
        await Expect(page.GetByText(folderTitle)).ToBeVisibleAsync();
        var link = page.GetByRole(AriaRole.Link, new() { Name = title });
        await Expect(link).ToHaveAttributeAsync("href", url);
        await Expect(link).ToHaveAttributeAsync("target", "_blank");
    }
}
