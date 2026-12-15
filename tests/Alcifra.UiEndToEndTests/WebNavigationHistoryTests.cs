using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Alcifra.UiEndToEndTests;

// Back/forward navigation history in the web workbench (#2829): the ribbon buttons walk the visited folders and the
// selected document, and the Alt+Left/Right chords do the same.
[Collection(UiCollection.Name)]
[Trait("Area", "ui-3")]
public class WebNavigationHistoryTests
{
    private readonly SelfHostedAppFixture _app;

    public WebNavigationHistoryTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task Back_and_forward_walk_the_visited_folder_and_document()
    {
        var page = await Ui.LoginAsync(_app);
        var list = page.Locator("[data-pane='list']");
        var detailHead = page.Locator(".wb-detail-head");
        var back = page.Locator("[data-testid='ribbon-back']");
        var forward = page.Locator("[data-testid='ribbon-forward']");

        await Expect(back).ToBeDisabledAsync();

        await page.GetByText("Demo Repository").First.ClickAsync();
        await Expect(list.Locator(".wb-list-row").Filter(new() { HasText = "Contracts" }).First).ToBeVisibleAsync(new() { Timeout = 20000 });
        await Expect(back).ToBeDisabledAsync(); // the first visited place has nothing behind it

        await list.Locator(".wb-list-row").Filter(new() { HasText = "Contracts" }).First.DblClickAsync();
        await Expect(list.Locator(".wb-list-row").Filter(new() { HasText = "Alpenglas AG" }).First).ToBeVisibleAsync(new() { Timeout = 20000 });
        await Expect(back).ToBeEnabledAsync();
        await list.Locator(".wb-list-row").Filter(new() { HasText = "Alpenglas AG" }).First.DblClickAsync();
        var offer = list.Locator(".wb-list-row").Filter(new() { HasText = "Offer 2026-022" }).First;
        await Expect(offer).ToBeVisibleAsync(new() { Timeout = 20000 });

        await offer.ClickAsync();
        await Expect(detailHead).ToContainTextAsync("Offer 2026-022", new() { Timeout = 20000 });
        await Expect(forward).ToBeDisabledAsync();

        // Back: the folder without the document selected.
        await back.ClickAsync();
        await Expect(list.Locator(".wb-list-row-selected")).ToHaveCountAsync(0, new() { Timeout = 20000 });
        await Expect(forward).ToBeEnabledAsync();

        // Forward: the document selected again.
        await forward.ClickAsync();
        await Expect(list.Locator(".wb-list-row-selected")).ToContainTextAsync("Offer 2026-022", new() { Timeout = 20000 });
        await Expect(detailHead).ToContainTextAsync("Offer 2026-022", new() { Timeout = 20000 });

        // Keyboard chords: Alt+Left/Right are the same navigation.
        await page.Keyboard.PressAsync("Alt+ArrowLeft");
        await Expect(list.Locator(".wb-list-row-selected")).ToHaveCountAsync(0, new() { Timeout = 20000 });
        await page.Keyboard.PressAsync("Alt+ArrowRight");
        await Expect(list.Locator(".wb-list-row-selected")).ToContainTextAsync("Offer 2026-022", new() { Timeout = 20000 });
    }
}
