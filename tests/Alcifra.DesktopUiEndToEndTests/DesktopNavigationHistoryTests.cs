using System.Text;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// Back/forward navigation history in the desktop workbench (#2829): visited folders and the selected document are
// restored in order, the ribbon commands enable/disable at the ends, and Forward replays the selected document.
[Collection(UiCollection.Name)]
public class DesktopNavigationHistoryTests
{
    private readonly SelfHostedAppFixture _app;

    public DesktopNavigationHistoryTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task Back_and_forward_walk_visited_folders_and_the_selected_document()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        var api = new AlcifraApiClient(await Ui.GetUserTokenAsync(_app.BaseUrl));

        var repo = (await api.Documents.GetRepositoriesAsync()).Single(n => n.Name == "Demo Repository");
        var tag = Guid.NewGuid().ToString("N")[..8];
        await api.Documents.CreateFolderAsync(repo.Href("children"), $"nav-a-{tag}");
        var branchA = (await api.Documents.GetChildrenAsync(repo.Href("children"))).Single(n => n.Name == $"nav-a-{tag}");
        await api.Documents.CreateFolderAsync(repo.Href("children"), $"nav-b-{tag}");
        var branchB = (await api.Documents.GetChildrenAsync(repo.Href("children"))).Single(n => n.Name == $"nav-b-{tag}");
        var fileName = $"nav-doc-{tag}.txt";
        await api.Documents.UploadFileAsync(branchB.Href("children"), fileName, Encoding.UTF8.GetBytes("body"), allowDuplicate: true);
        var document = (await api.Documents.GetChildrenAsync(branchB.Href("children")))
            .Single(n => n.Name == Path.GetFileNameWithoutExtension(fileName));

        var vm = new MainWindowViewModel();
        await vm.InitializeSessionAsync(api, SelfHostedAppFixture.AdminEmail);
        await WaitForAsync(() => vm.Tree.Count > 0);
        Assert.False(vm.CanGoBack); // the repository-list root at sign-in is the first visited place
        Assert.False(vm.CanGoForward);

        await vm.OpenFolderAsync(branchA.Href("self"));
        await WaitForAsync(() => vm.CurrentFolderId == branchA.Id);
        await vm.OpenFolderAsync(branchB.Href("self"));
        await WaitForAsync(() => vm.CurrentFolderId == branchB.Id && vm.Items.Any(i => i.Id == document.Id));

        vm.SelectedItem = vm.Items.Single(i => i.Id == document.Id);
        await WaitForAsync(() => vm.SelectedItem?.Id == document.Id);
        Assert.False(vm.CanGoForward);

        // Back once: the folder without a selection (the visit before the document).
        await vm.GoBackCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.CurrentFolderId == branchB.Id && vm.SelectedItem is null);
        Assert.True(vm.CanGoForward);

        // Back again: branch A.
        await vm.GoBackCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.CurrentFolderId == branchA.Id && vm.SelectedItem is null);

        // Forward twice: branch B, then the selected document.
        await vm.GoForwardCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.CurrentFolderId == branchB.Id);
        await vm.GoForwardCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.CurrentFolderId == branchB.Id && vm.SelectedItem?.Id == document.Id);
        Assert.False(vm.CanGoForward);
    }

    private static async Task WaitForAsync(Func<bool> condition, int seconds = 20)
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
