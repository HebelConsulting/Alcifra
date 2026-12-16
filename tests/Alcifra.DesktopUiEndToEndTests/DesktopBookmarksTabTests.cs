using Alcifra.ApiClient.Bookmarks;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.UiEndToEndTests;

// The desktop Bookmarks tab (#2080, ADR 1062): the files the caller can read, their nested bookmarks, and opening
// a web bookmark in the system browser — read-only, order and nesting belong to the browser.
[Collection(UiCollection.Name)]
public class DesktopBookmarksTabTests
{
    private readonly SelfHostedAppFixture _app;

    public DesktopBookmarksTabTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task Tab_lists_the_bookmark_files_and_opens_a_web_bookmark()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        var api = new AlcifraApiClient(await Ui.GetUserTokenAsync(_app.BaseUrl));
        var remote = new BookmarksClient(api.Core);
        var personal = (await BookmarkSync.FilesAsync(remote, default)).Single(f => f.IsPersonal);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var folderTitle = $"Work {suffix}";
        var title = $"Docs {suffix}";
        var scriptTitle = $"Bookmarklet {suffix}";
        var url = $"https://example.test/docs/{suffix}";
        await BookmarkSync.RunAsync(remote, personal.Id, @base: null,
        [
            new BookmarkNode($"f-{suffix}", folderTitle, null, [new BookmarkNode($"b-{suffix}", title, url)]),
            new BookmarkNode($"js-{suffix}", scriptTitle, "javascript:alert(1)"),
        ], default);

        var shell = new TestShell();
        var opened = new List<string>();
        var vm = new BookmarksTabViewModel(shell, () => api) { OpenUrl = opened.Add };
        await vm.LoadAsync();

        Assert.Contains(vm.Files, f => f.IsPersonal);
        Assert.NotNull(vm.SelectedFile);
        var folder = vm.Bookmarks.Single(b => b.Title == folderTitle);
        Assert.True(folder.IsFolder);
        var docs = folder.Children.Single(b => b.Title == title);
        Assert.Equal(url, docs.Url);

        vm.SelectedBookmark = docs;
        Assert.True(vm.CanOpen);
        vm.OpenSelectedCommand.Execute(null);
        Assert.Equal(url, Assert.Single(opened));

        // A script address is not opened through the desktop's browser launch; the status line says why.
        vm.SelectedBookmark = vm.Bookmarks.Single(b => b.Title == scriptTitle);
        vm.OpenSelectedCommand.Execute(null);
        Assert.Single(opened);
        Assert.Equal(Strings.Get("MobBookmarkNoOpen"), shell.Reports[^1]);
    }
}
