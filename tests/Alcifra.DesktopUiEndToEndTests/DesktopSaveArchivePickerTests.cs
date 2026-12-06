using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// The save-archive picker (#2633, owner decision 2026-12-06): the checkbox tree of the workbench's filing roots, the
// node the dialog was raised on revealed and ticked, one selection to commit, and a parent's tick clearing its
// descendants' — driven against the running Api through the real desktop client.
[Collection(UiCollection.Name)]
public class DesktopSaveArchivePickerTests
{
    private readonly SelfHostedAppFixture _app;

    public DesktopSaveArchivePickerTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task The_picker_reveals_the_raised_node_and_collapses_a_parents_tick()
    {
        var api = new AlcifraApiClient(await Ui.GetUserTokenAsync(_app.BaseUrl));

        // Its own repository and folder (ADR 0884: a mutating test creates what it mutates).
        var repoName = $"Picker {Guid.NewGuid():N}";
        await api.Documents.CreateRepositoryAsync(repoName);
        var repo = (await api.Documents.GetRepositoriesAsync()).Single(r => r.Name == repoName);
        var childrenHref = repo.Links!.Href("children")!;
        await api.Documents.CreateFolderAsync(childrenHref, "Contracts");
        var folder = (await api.Documents.GetChildrenAsync(childrenHref)).Single(c => c.Name == "Contracts");

        var vm = new SaveArchiveViewModel(api, folder.Id, folder.Name, folder.Links);
        await vm.LoadAsync();

        // The raised folder is revealed through its advertised `parent` rels, its branch opened, and it is ticked.
        Assert.Contains(folder.Id, vm.CheckedIds);
        var selection = vm.BuildSelection();
        Assert.NotNull(selection);
        Assert.Equal(folder.Id, selection!.PrimaryId);

        // Ticking the repository root clears the folder's tick beneath it: the tick reads as the subtree it is.
        var root = vm.Roots.Single(node => node.Id == repo.Id);
        root.IsChecked = true;
        Assert.Contains(repo.Id, vm.CheckedIds);
        Assert.DoesNotContain(folder.Id, vm.CheckedIds);

        // The personal space is offered as a root (owner decision: it is the user's own content).
        Assert.Contains(vm.Roots, node => node.IsPersonal);
    }
}
