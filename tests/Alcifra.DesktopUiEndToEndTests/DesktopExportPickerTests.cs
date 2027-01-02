using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// The export picker (#3155): the Save archive picker in export mode, listing every active shared repository
// through the CanExport-gated scope=export listing, with Select all repositories and the export options. Driven
// against the running Api through the real desktop client.
[Collection(UiCollection.Name)]
public class DesktopExportPickerTests
{
    private readonly SelfHostedAppFixture _app;

    public DesktopExportPickerTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task Export_mode_lists_every_shared_repository_and_select_all_ticks_them()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        var api = new AlcifraApiClient(await Ui.GetUserTokenAsync(_app.BaseUrl));

        var firstName = $"Export Picker A {Guid.NewGuid():N}";
        var secondName = $"Export Picker B {Guid.NewGuid():N}";
        await api.Documents.CreateRepositoryAsync(firstName);
        await api.Documents.CreateRepositoryAsync(secondName);
        var repos = await api.Documents.GetRepositoriesAsync();
        var first = repos.Single(r => r.Name == firstName);
        var second = repos.Single(r => r.Name == secondName);

        var vm = new SaveArchiveViewModel(api, Guid.Empty, string.Empty, null, forExport: true);
        await vm.LoadAsync();

        Assert.True(vm.IsExport);
        Assert.True(vm.CanSelectAllSharedRepositories);
        vm.SelectAllSharedRepositories();
        var selection = vm.BuildSelection();
        Assert.NotNull(selection);
        Assert.Contains(first.Id, new[] { selection!.PrimaryId }.Concat(selection.AdditionalIds));
        Assert.Contains(second.Id, new[] { selection!.PrimaryId }.Concat(selection.AdditionalIds));
        Assert.False(selection.ActiveOnly);
        Assert.False(selection.IncludePermissions);

        // Export options travel on the selection; every ticked shared repository is an anchor.
        vm.ActiveOnly = true;
        vm.IncludePermissions = true;
        var withOptions = vm.BuildSelection()!;
        Assert.True(withOptions.ActiveOnly);
        Assert.True(withOptions.IncludePermissions);

        // The picker also loads children through the export-scope listing, so a folder of an unseen repository
        // is expandable for a CanExport caller.
        var node = vm.Roots.Single(r => r.Id == first.Id);
        await node.EnsureExpandedAsync();
        Assert.NotNull(node.Children);
    }
}
