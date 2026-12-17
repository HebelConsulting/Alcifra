using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// The save-archive picker (#2633, owner decision 2026-12-06): the checkbox tree of the workbench's filing roots, the
// node the dialog was raised on revealed and ticked, one selection to commit, and a parent's tick cascading down
// its descendants read-only (#2895) — driven against the running Api through the real desktop client.
[Collection(UiCollection.Name)]
public class DesktopSaveArchivePickerTests
{
    private readonly SelfHostedAppFixture _app;

    public DesktopSaveArchivePickerTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task The_picker_reveals_the_raised_node_and_a_parents_tick_cascades_read_only()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        var api = new AlcifraApiClient(await Ui.GetUserTokenAsync(_app.BaseUrl));

        // Its own repository and folders (ADR 0884: a mutating test creates what it mutates).
        var repoName = $"Picker {Guid.NewGuid():N}";
        await api.Documents.CreateRepositoryAsync(repoName);
        var repo = (await api.Documents.GetRepositoriesAsync()).Single(r => r.Name == repoName);
        var childrenHref = repo.Links!.Href("children")!;
        await api.Documents.CreateFolderAsync(childrenHref, "Contracts");
        var folder = (await api.Documents.GetChildrenAsync(childrenHref)).Single(c => c.Name == "Contracts");
        await api.Documents.CreateFolderAsync(folder.Links!.Href("children")!, "2026");
        var child = (await api.Documents.GetChildrenAsync(folder.Links!.Href("children")!)).Single(c => c.Name == "2026");

        var vm = new SaveArchiveViewModel(api, folder.Id, folder.Name, folder.Links);
        await vm.LoadAsync();

        // The raised folder is revealed through its advertised `parent` rels, its branch opened, and it is ticked.
        Assert.Contains(folder.Id, vm.CheckedIds);
        var selection = vm.BuildSelection();
        Assert.NotNull(selection);
        Assert.Equal(folder.Id, selection!.PrimaryId);

        // Expanding the ticked folder loads its child already ticked and read-only: the subtree visibly travels.
        var root = vm.Roots.Single(node => node.Id == repo.Id);
        var folderNode = root.Children.Single(node => node.Id == folder.Id);
        await folderNode.EnsureExpandedAsync();
        var childNode = folderNode.Children.Single(node => node.Id == child.Id);
        Assert.True(childNode.IsChecked);
        Assert.True(childNode.IsCheckedReadOnly);

        // Ticking the repository root ticks every loaded descendant read-only, and the anchors stay the root alone.
        root.IsChecked = true;
        Assert.True(folderNode.IsChecked);
        Assert.True(folderNode.IsCheckedReadOnly);
        Assert.True(childNode.IsChecked);
        Assert.True(childNode.IsCheckedReadOnly);
        Assert.Equal([repo.Id], vm.CheckedIds);
        Assert.Equal(repo.Id, vm.BuildSelection()!.PrimaryId);

        // Unticking the root clears and releases the descendants so a wanted child can be ticked on its own.
        root.IsChecked = false;
        Assert.False(folderNode.IsChecked);
        Assert.False(folderNode.IsCheckedReadOnly);
        Assert.False(childNode.IsChecked);
        Assert.False(childNode.IsCheckedReadOnly);
        folderNode.IsChecked = true;
        Assert.True(childNode.IsChecked);
        Assert.True(childNode.IsCheckedReadOnly);
        Assert.Equal([folder.Id], vm.CheckedIds);

        // The personal space is offered as a root (owner decision: it is the user's own content).
        Assert.Contains(vm.Roots, node => node.IsPersonal);
    }
}
