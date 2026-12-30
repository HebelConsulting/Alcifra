using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Alcifra.UiEndToEndTests;

// The web's save-archive surface (#2633, ADR 1136's web slice): the tree's context menu opens the checkbox tree of the
// workbench's filing roots with the node it was raised on already ticked, and the ticks ARE the selection the Save
// button commits. The picker is now offered only where an archive could be made (owner, 2026-12-30): the tenant has
// its recovery certificate and the caller an enrolled reader key, so the setup provides both; the download itself is
// the desktop's walk.
[Collection(UiCollection.Name)]
[Trait("Area", "ui-1")]
public class WebSaveArchiveTests
{
    private readonly SelfHostedAppFixture _app;

    public WebSaveArchiveTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task The_tree_menu_opens_the_checkbox_tree_with_the_raised_node_ticked()
    {
        using var http = new HttpClient { BaseAddress = new Uri(_app.BaseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await Ui.GetUserTokenAsync(_app.BaseUrl));
        await using var enrolment = await Alcifra.TestSupport.TestKeyEnrolment.EnrolAsync(
            http, SelfHostedAppFixture.AdminEmail, $"Archive {Guid.NewGuid():N}"[..16]);
        await EnsureRecoveryCertificateAsync(http);

        var page = await Ui.LoginAsync(_app);
        var tree = page.Locator("[data-pane='tree']");
        var root = tree.Locator(".mud-treeview-item-content").Filter(new() { HasText = "Demo Repository" }).First;
        await Expect(root).ToBeVisibleAsync();

        await root.ClickAsync(new() { Button = MouseButton.Right });
        await page.Locator(".mud-menu-item").Filter(new() { HasText = "Save archive" }).First.ClickAsync();

        var dialog = page.Locator(".mud-dialog").First;
        await Expect(dialog).ToBeVisibleAsync();

        // The raised node is ticked, and the footer states the selection — the ticks ARE the selection.
        await Expect(dialog.GetByText("1 selected")).ToBeVisibleAsync();
        // Exact: the saved-filter row's own button ("Save filter") shares the prefix, and GetByRole's Name is a
        // SUBSTRING match (ADR 0875) — without Exact this locator resolves to two buttons.
        var save = dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true });
        await Expect(save).ToBeEnabledAsync();

        var raisedRow = dialog.Locator(".mud-treeview-item-content").Filter(new() { HasText = "Demo Repository" }).First;
        var raisedCheckbox = raisedRow.Locator("input[type='checkbox']").First;
        await Expect(raisedCheckbox).ToBeCheckedAsync();

        // A tick takes the subtree with it: expanding the ticked root loads its child folders ALREADY ticked and
        // held read-only, so the display reads as everything the export takes (#2895).
        await raisedRow.Locator(".mud-treeview-item-arrow").ClickAsync();
        var childRow = dialog.Locator(".mud-treeview-item-content").Filter(new() { HasText = "Contracts" }).First;
        var childCheckbox = childRow.Locator("input[type='checkbox']").First;
        await Expect(childCheckbox).ToBeCheckedAsync();
        await Expect(childCheckbox).ToBeDisabledAsync();

        // Un-ticking the parent releases the descendants too, and leaves nothing selected, so Save goes away as
        // an action rather than promising an empty archive.
        await raisedCheckbox.UncheckAsync();
        await Expect(childCheckbox).Not.ToBeCheckedAsync();
        await Expect(childCheckbox).ToBeEnabledAsync();
        await Expect(save).ToBeDisabledAsync();

        // A different root's tick is a selection again.
        var firstRoot = dialog.Locator(".mud-treeview-item").First;
        await firstRoot.Locator("input[type='checkbox']").First.CheckAsync();
        await Expect(save).ToBeEnabledAsync();
        await Expect(dialog.GetByText("1 selected")).ToBeVisibleAsync();

        await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await Expect(dialog).ToBeHiddenAsync();
    }

    private static async Task EnsureRecoveryCertificateAsync(HttpClient http)
    {
        var root = await http.GetFromJsonAsync<JsonElement>("/api");
        var settingsHref = root.GetProperty("links").EnumerateArray()
            .First(l => l.GetProperty("rel").GetString() == "tenantSettings").GetProperty("href").GetString()!;
        var settings = await http.GetFromJsonAsync<JsonElement>(settingsHref);
        var recoveryHref = settings.GetProperty("links").EnumerateArray()
            .First(l => l.GetProperty("rel").GetString() == "settings-recovery-certificate").GetProperty("href").GetString()!;
        using var read = await http.GetAsync(recoveryHref);
        read.EnsureSuccessStatusCode();
        if (JsonDocument.Parse(await read.Content.ReadAsStringAsync()).RootElement.GetProperty("configured").GetBoolean())
        {
            return;
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Demo recovery", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        using var write = new HttpRequestMessage(HttpMethod.Put, recoveryHref)
        {
            Content = JsonContent.Create(new { certificatePem = certificate.ExportCertificatePem() }),
        };
        write.Headers.IfMatch.Add(new EntityTagHeaderValue(read.Headers.ETag!.Tag));
        using var written = await http.SendAsync(write);
        written.EnsureSuccessStatusCode();
    }
}
