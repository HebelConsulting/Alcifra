using System.Globalization;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.UiEndToEndTests;

// The GUI-tree Personal space grouping (ADR "GUI-tree Personal space grouping"): the desktop Personal node nests
// the Intray + Check-out launcher nodes above its real subfolders (mirroring /Alcifra/Personal), and selecting a
// launcher switches to the matching bottom tab — driven through the real VM against the running Api.
[Collection(UiCollection.Name)]
public class DesktopPersonalSpaceTreeTests
{
    private readonly SelfHostedAppFixture _app;

    public DesktopPersonalSpaceTreeTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task Personal_node_nests_intray_and_checkout_launchers_that_switch_tabs()
    {
        DesktopClientOptions.ApiBaseUrl = _app.BaseUrl;
        var vm = new MainWindowViewModel();

        var log = await vm.PersonalLaunchersSelfTestAsync(await Ui.GetUserTokenAsync(_app.BaseUrl));

        Assert.All(log, line => Assert.StartsWith("OK", line));
    }

    [Fact]
    public void Launcher_node_carries_the_right_icon_and_target_tab()
    {
        var intray = new TreeNodeViewModel(Guid.Empty, "Intray", false, null, personalKind: "intray");
        var checkout = new TreeNodeViewModel(Guid.Empty, "Check-out", false, null, personalKind: "checkout");

        Assert.True(intray.IsLauncher);
        Assert.Equal(1, intray.LauncherTab);
        Assert.Equal("mdi-inbox-arrow-down", intray.IconValue);

        Assert.True(checkout.IsLauncher);
        Assert.Equal(2, checkout.LauncherTab);
        Assert.Equal("mdi-lock-open-variant-outline", checkout.IconValue);
    }

    [Fact]
    public void A_provisioned_personal_folder_is_shown_localized_and_is_not_a_launcher()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de");
            var node = new TreeNodeViewModel(Guid.NewGuid(), "My Documents", hasSubfolders: true, loadChildren: null,
                personalKind: PersonalKinds.MyDocuments);

            Assert.False(node.IsLauncher);
            Assert.Equal("Meine Dokumente", node.DisplayName);
            Assert.Equal("My Documents", node.Name);   // the stored name stays canonical for protocols and rename
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
