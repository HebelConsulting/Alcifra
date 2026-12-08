using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Alcifra.UiEndToEndTests;

// The shared document filter at the SEARCH tab (#2674): the archive dialog's own grammar refines the results through
// the server's filter door, and an INVALID filter never runs a search — the results stay as they were with the reason
// shown, because silently searching unfiltered is the failure this slice exists to prevent.
[Collection(UiCollection.Name)]
[Trait("Area", "ui-4")]
public class WebSearchSharedFilterTests
{
    private const string Doc = "Invoice AG-2026-031";

    private readonly SelfHostedAppFixture _app;

    public WebSearchSharedFilterTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task The_shared_filter_narrows_results_and_an_invalid_filter_never_searches()
    {
        var page = await Ui.LoginAsync(_app);
        await page.Locator(".wb-tab[aria-label=\"Search\"]").First.ClickAsync();

        var input = page.Locator("input[placeholder*='Search by name']");
        var result = page.Locator(".wb-search-results .wb-list-row").Filter(new() { HasText = Doc });

        // Poll until the document is indexed (startup reindex is async).
        for (var i = 0; i < 30; i++)
        {
            await RunSearchAsync(input);
            if (await result.IsVisibleAsync())
            {
                break;
            }

            await Task.Delay(1000);
        }

        await Expect(result).ToBeVisibleAsync();

        // The archive dialog's own field: a negated name glob leaves the document out.
        await page.GetByRole(AriaRole.Button, new() { Name = "Filters" }).ClickAsync();
        var filter = page.Locator("input[placeholder*='Narrows the results']");
        await FillMudAsync(filter, $"name != \"{Doc}\"");
        for (var i = 0; i < 30; i++)
        {
            await RunSearchAsync(input);
            if (!await result.IsVisibleAsync())
            {
                break;
            }

            await Task.Delay(1000);
        }

        await Expect(result).Not.ToBeVisibleAsync();

        // An INVALID filter does not run: the last results stay (still hidden here) and the reason is shown.
        await FillMudAsync(filter, "name ~");
        await RunSearchAsync(input);
        await Expect(page.Locator(".mud-typography").Filter(new() { HasText = "The filter is not valid" })).ToBeVisibleAsync();
        await Expect(result).Not.ToBeVisibleAsync();

        // A matching glob brings it back.
        await FillMudAsync(filter, $"name = \"{Doc}\"");
        for (var i = 0; i < 30; i++)
        {
            await RunSearchAsync(input);
            if (await result.IsVisibleAsync())
            {
                break;
            }

            await Task.Delay(1000);
        }

        await Expect(result).ToBeVisibleAsync();
    }

    private static async Task RunSearchAsync(ILocator input)
    {
        await input.FillAsync("Invoice");
        await input.PressAsync("Enter");
    }

    private static async Task FillMudAsync(ILocator field, string value)
    {
        await field.FillAsync(value);
        await field.BlurAsync();
    }
}
