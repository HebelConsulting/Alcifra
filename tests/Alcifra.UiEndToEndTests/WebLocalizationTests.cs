using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Alcifra.UiEndToEndTests;

// The web i18n slice (ADR "Web UI localization — shared resources" + "Web language flag switcher"): the workbench
// chrome is localized from the shared resources, and the flag-dropdown language switcher (to the right of the
// notifications bell) persists the choice + reloads the app in that language. Verifies the German satellite
// actually loads in Blazor WASM (Repositories tab → "Archive").
[Collection(UiCollection.Name)]
[Trait("Area", "ui-1")]
public class WebLocalizationTests
{
    private readonly SelfHostedAppFixture _app;

    public WebLocalizationTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task The_sign_in_page_persists_the_language_choice_without_csp_errors()
    {
        var context = await _app.Browser.NewContextAsync();
        try
        {
            var page = await context.NewPageAsync();
            var cspErrors = new List<string>();
            page.Console += (_, message) =>
            {
                if (message.Type == "error" && message.Text.Contains("Content Security Policy", StringComparison.Ordinal))
                {
                    cspErrors.Add(message.Text);
                }
            };

            await page.GotoAsync($"{_app.BaseUrl}/Account/Login", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

            // No inline event-handler attributes remain, and none of the CSP violations they logged appear (#2948).
            var inlineHandlers = await page.EvaluateAsync<string[]>(
                "() => Array.from(document.querySelectorAll('*')).flatMap(el => Array.from(el.attributes).map(a => a.name)).filter(name => /^on/i.test(name))");
            Assert.Empty(inlineHandlers);
            Assert.Empty(cspErrors);

            await page.Locator(".lang-link[data-lang='de']").ClickAsync();

            // The click persists the choice for the workbench and the SetLanguage navigation re-renders in German.
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "de");
            Assert.Equal("de", await page.EvaluateAsync<string>("() => localStorage.getItem('alcifra.lang')"));
            Assert.Empty(cspErrors);
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    [Fact]
    public async Task Switching_the_language_localizes_the_workbench()
    {
        var page = await Ui.LoginAsync(_app);

        // Default English: the first tab's (localized) label is "Repositories". Tabs are icon-only (#298), so the
        // label lives in aria-label/title, not visible text — assert on the aria-label, which is still localized.
        await Expect(page.Locator(".wb-tab").First).ToHaveAttributeAsync("aria-label", "Repositories");

        // Language flag dropdown (right of the notifications bell) → the "Deutsch" item.
        await page.Locator(".wb-langbtn").ClickAsync();
        await page.GetByText("Deutsch").First.ClickAsync();

        // The app reloads (silent re-auth) in German — the Repositories tab's label is now "Archive".
        await Expect(page.Locator(".wb-tab").First).ToHaveAttributeAsync("aria-label", "Archive", new() { Timeout = 25000 });

        // The app-bar account menu is localized too (extending ADR "Web UI localization — shared resources"):
        // opening it shows the German "Log out" = "Abmelden".
        await page.Locator(".wb-userbox").ClickAsync();
        await Expect(page.GetByText("Abmelden").First).ToBeVisibleAsync();
    }
}
