using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Alcifra.SelfHosting;

namespace Alcifra.ManualCapture;

// Captures the web (Blazor workbench) screens: stands up the real app via the shared SelfHostedApp engine (ADR
// 0502), drives the real interactive OIDC login with system Chrome (Playwright), and screenshots each bottom tab at
// a fixed viewport for consistent framing. Heavy (Testcontainers + Chrome, like the UI-E2E suite), so it runs on
// `main` only — the PR gate uses the cheap desktop capture.
public static partial class WebCapture
{
    // A fixed, generous 16:10 viewport so every web screenshot has identical dimensions in the manual.
    // Wide enough that all 13 bottom tabs fit without horizontal overflow — otherwise clicking a right-side tab
    // (Tags/Tenant) makes the browser scroll the workbench right to bring it into view, clipping the left panes.
    private static readonly int ViewportWidth = 1680;
    private static readonly int ViewportHeight = 900;

    /// <summary>Figures whose capture was skipped — reported at the end, and non-empty means a STALE figure.</summary>
    /// <remarks>
    /// Each capture swallows its own failure so one bad step does not cost the other thirty shots. The cost of
    /// that is invisible staleness: a skipped capture leaves the PREVIOUS PNG in place, so the manual keeps
    /// shipping a picture of an older app with nothing failing anywhere. That is how the personal-space figure
    /// went on being published after the space stopped being called "Personal" (ADR 0671) — the capture timed
    /// out looking for a node by its old name, printed one line among hundreds, and the stale figure shipped.
    ///
    /// So the swallow stays and the SILENCE goes: every skip is collected and named together at the end.
    /// </remarks>
    private static readonly List<string> Skipped = [];

    // The harness's logger (ADR 0906), set by RunAsync for the one run this process makes; the capture steps below
    // are static and many, so they read it here rather than each taking it as a parameter.
    private static ILogger Log = NullLogger.Instance;

    // The language the app is shown in (ADR 1011): "en", or "de" for the German manual's figures. Labels the capture
    // clicks are looked up in the app's own strings (L), so the same steps find the same controls in either language.
    private static string Lang = "en";

    private static string L(string key) => global::Alcifra.Localization.Strings.Get(key);

    // The browser's locale for the language (lang.js reads it), and the saved choice the language switcher writes,
    // so the server's sign-in page and the app agree.
    private static string Locale => Lang == "de" ? "de-CH" : "en-US";

    private static Task ChooseLanguageAsync(IBrowserContext context) =>
        context.AddInitScriptAsync($"try {{ localStorage.setItem('alcifra.lang', '{Lang}'); }} catch (e) {{ }}");

    public static async Task RunAsync(string outDir, ILogger log, string lang = "en", string? only = null)
    {
        Lang = lang;
        Log = log;
        Skipped.Clear();

        // The vendor key the staged TestModule verifies its licence with (#2590): generated per run, its private half
        // signing the strict capture tenant's licence — the same pair the desktop live capture generates.
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // Freeze the app's demo clock so the audit / tasks / my-work screens are byte-stable run-to-run (ADR 0510).
        // Matches the desktop capture's fixed clock (MainWindowViewModel.ScreenshotClock) so both halves of the
        // manual read the same date.
        // WithOcrSidecar: the external-link landing figure is supposed to show the document thumbnail (#476),
        // and nothing else in the deployment can rasterise a PDF. Only this harness asks for it — the UI suites
        // would pay the image build for a picture they never take.
        await using var app = new SelfHostedApp
        {
            DemoClock = "2026-06-01T09:00:00Z",
            WithOcrSidecar = true,
            Logger = log,
            // The sealed-audience figures (#2314) enrol invented, unattested certificates; the demo tenant admits
            // them only when this is set, which no other deployment of the seed does.
            ExtraEnvironment = new Dictionary<string, string> { ["Demo__Certificates__UnattestedAllowed"] = "true" },
            // The strict capture tenant (#2590): a capture-only strict tenant, the staged TestModule answering its
            // reader certificates, and the bootstrapped platform administrator that provisions it. Its web figure is
            // the browser's metadata-only side of the same document (the desktop figures read the envelope).
            StrictTenantName = StrictCaptureFixture.TenantName,
            PlatformAdminClientId = StrictCaptureFixture.PlatformAdminClientId,
            PlatformAdminClientSecret = StrictCaptureFixture.PlatformAdminClientSecret,
            TestModuleVerifyKeyPem = vendorKey.ExportSubjectPublicKeyInfoPem(),
        };
        Log.LogInformation("[web] booting the self-hosted app (Postgres + SeaweedFS + OpenSearch + Tika + Gotenberg + API)…");
        await app.StartAsync();
        Log.LogInformation("[web] app ready at {BaseUrl}", app.BaseUrl);

        // Before any screen is shot: the sealed document and the invented keys its two figures show (#2314).
        await SealedAudienceFixture.EnsureAsync(app.BaseUrl, await SelfHostedLogin.GetUserTokenAsync(app.BaseUrl), log, app.ApiLog);

        using var playwright = await Playwright.CreateAsync();
        // Software rasterization (#832): GPU compositing rounds an overlay's alpha blend ±1/255 differently
        // per run — the tablet figure's standing touch affordance (a composited circle) was the last file
        // that would not byte-stabilize, its entire diff single-LSB. CPU raster is deterministic.
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Channel = "chrome",
            Headless = true,
            Args =
            [
                "--disable-gpu", "--disable-gpu-compositing",
                // Chromium's own pixel-test determinism set: without it, anti-aliased edges blend ±1/255
                // differently per run (measured: two figures whose entire diff was single-LSB).
                "--deterministic-mode", "--force-color-profile=srgb", "--disable-lcd-text",
                "--disable-partial-raster", "--disable-skia-runtime-opts", "--force-device-scale-factor=1",
            ],
        });
        if (only == "strict-sealed")
        {
            // Iterating on the one strict web figure: boot the app, boot the strict tenant and shoot it, without
            // re-driving the thirty demo figures this run exists for.
            await CaptureStrictWebAsync(browser, app.BaseUrl, vendorKey, outDir);
            return;
        }

        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            Locale = Locale,
            ViewportSize = new ViewportSize { Width = ViewportWidth, Height = ViewportHeight },
            ColorScheme = ColorScheme.Light,
            // The client formats every timestamp in the BROWSER's zone (SessionTimeZone.Current), so an unpinned
            // context renders the figures in the capturing machine's local time — every time-bearing figure
            // churned between a Zurich laptop and the UTC runner that regenerates main's manual.
            TimezoneId = "UTC",
        });
        // Pre-dismiss the one-time post-logon desktop-client promo (ADR 0505): on a fresh context its modal
        // would overlay the workbench and its scrim intercepts pointer events, breaking every post-login capture.
        await context.AddInitScriptAsync("try { localStorage.setItem('sa.desktopClientNoticeDismissed', '1'); } catch (e) { }");

        await ChooseLanguageAsync(context);
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(60000);
        // Name the client-side exception whenever the workbench lands on its error bar: a broken page otherwise
        // photographs as a series of "skipped" figures with no cause (#2465). The console carries the login page's
        // CSP notes too — noise, but a few lines per run is a fair price for never failing blind.
        page.Console += (_, msg) => { if (msg.Type == "error") Log.LogWarning("[web] console error: {Text}", msg.Text); };
        page.PageError += (_, err) => Log.LogWarning("[web] page error: {Text}", err);

        // Land on the SPA (DOMContentLoaded, not NetworkIdle — a Blazor WASM SPA never goes network-idle).
        await page.GotoAsync(app.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByText(global::Alcifra.Localization.Strings.ProductName).First.WaitForAsync();
        // The "Alcifra" app-bar text renders before the landing content: the login prompt is inside an
        // <AuthorizeView> that only fills in once the Blazor auth state resolves. Wait for the "Log in" button so
        // the before-login shot captures the actual login page, not an empty body under the app bar.
        await page.GetByText(LoginRegex()).First.WaitForAsync();

        foreach (var screen in Screens.Web.Where(s => s.BeforeLogin))
        {
            await ShotAsync(page, outDir, screen.Name);
        }

        // The notification bell's unread badge is fetched during MainLayout's init, which lands AFTER login — so
        // every figure with an app bar was a coin flip on whether the badge had arrived (#868). That is the churn
        // this harness kept producing: web-phone-detail.png alternated on nothing but that badge.
        //
        // Waiting for the response is the fix rather than hiding the badge, because the badge is real UI: the
        // manual should show what a user sees, and what it must not do is show it only half the time. Armed
        // BEFORE login (the response can land before the await otherwise) and bounded, so a build where the call
        // never happens degrades to the old timing rather than hanging for the 60 s page timeout.
        await LoginAndSettleBadgeAsync(page);

        foreach (var screen in Screens.Web.Where(s => !s.BeforeLogin))
        {
            if (screen.Tab is { } tab)
            {
                Log.LogInformation("[web] opening tab '{Tab}'", tab);
                // Tabs are icon-only (#298) — the label is in aria-label, not visible text.
                await page.Locator($".wb-tab[aria-label='{L(tab)}']").First.ClickAsync();
                // Let the tab's panel render + any first-load fetch settle before the shot.
                await page.WaitForTimeoutAsync(1500);
            }

            await EnrichAsync(page, screen.Name);
            await ShotAsync(page, outDir, screen.Name);
        }

        await CapturePersonalLaunchersAsync(page, outDir);
        await CaptureVersionsAsync(page, outDir);
        await CaptureChatAsync(page, outDir);
        await CaptureAnnotationsAsync(page, outDir);
        await CaptureVersionCompareAsync(page, outDir);

        // The same renderer wedge the annotation figures guard against (#2465) strikes this dialog's close too: in
        // the 2026-12-02 regeneration a "removeChild of null" console error landed right after the version-compare
        // shot and left the Blazor error bar up, which intercepts every click — so the NEXT captures
        // (sealed-audience, sealed-inspect) were skipped on 60 s timeouts with no cause of their own. A fresh page
        // before the sealed figures photographs a working app; the crash stays logged and named in #2465.
        await RecoverFromRendererCrashAsync(page);
        await CaptureSealedDialogsAsync(page, outDir);
        await CaptureWebDavAsync(page, outDir);
        await CaptureExternalLinksAsync(context, page, outDir);
        await CaptureMobileTiersAsync(context, app.BaseUrl, outDir);
        await CaptureStrictWebAsync(browser, app.BaseUrl, vendorKey, outDir);

        // Named together, at the end, where they cannot be lost among the hundreds of lines above. A skipped
        // figure is a STALE figure — the previous PNG is still on disk and still ships.
        if (Skipped.Count > 0)
        {
            Log.LogWarning("[web] {Count} FIGURE(S) NOT REGENERATED — the manual will ship the "
                + "PREVIOUS picture for each: {Figures}", Skipped.Count, string.Join(", ", Skipped));
        }
    }

    // The Personal space expanded, showing the Intray and Check-out launchers — the figure for the manual's
    // "How documents get in" section (#467).
    //
    // Worth a bespoke capture rather than reusing the repositories shot: those two nodes are what a reader has to
    // find in order to use half the ingestion routes, and they are only visible once Personal is EXPANDED. A
    // screenshot of the collapsed tree would illustrate the section by omitting its subject.
    private static async Task CapturePersonalLaunchersAsync(IPage page, string outDir)
    {
        try
        {
            await page.Locator($".wb-tab[aria-label='{L("TabRepositories")}']").First.ClickAsync();
            // The personal space is named after its OWNER (ADR 0671), not the literal "Personal" it used to be.
            // Filtering on the old name matched nothing, so this capture timed out and was SKIPPED — and because
            // a skip only prints a line and leaves the previous PNG in place, the manual kept shipping a figure
            // of an older app with nothing failing. A screenshot that silently does not regenerate is the same
            // class of defect as a test that silently does not assert.
            var personal = page.Locator("[data-pane='tree'] .mud-treeview-item-content")
                .Filter(new() { HasText = SelfHostedApp.AdminDisplayName }).First;
            await personal.WaitForAsync(new() { Timeout = 10000 });

            // Expanding is the arrow, not the node — clicking the node SELECTS it (and a launcher click would
            // switch tabs, which is the opposite of what this figure shows).
            await personal.Locator(".mud-treeview-item-arrow").ClickAsync();
            await page.Locator("[data-drop-intray]").First.WaitForAsync(new() { Timeout = 10000 });
            await page.WaitForTimeoutAsync(500);

            await ShotAsync(page, outDir, "personal-launchers");
        }
        catch (Exception e)
        {
            // A missing figure is better than a failed regeneration: the script also refreshes 30 other shots.
            Skipped.Add("personal-launchers");
            Log.LogWarning("[web] personal-launchers skipped: {Reason}", e.Message);
        }
    }

    // "Encrypted for…" and "Inspect seal…" on the sealed document the fixture filed (#2314) — the two figures the
    // manual's audience/seal prose stands on. Both are dialogs reached from the row's ⋮ menu, so both drive the same
    // row; the document and the invented keys it is sealed to come from SealedAudienceFixture, never from the seed.
    private static async Task CaptureSealedDialogsAsync(IPage page, string outDir)
    {
        // The audience: its manager and member, and the readers who may be added (the one who left is one again).
        await CaptureSealedDialogAsync(page, outDir, "action-audience", ".wb-audience-row", expandFirstPanel: false, "sealed-audience");

        // The seal inspection: the envelope's recipients matched to the invention's key labels, with one member's
        // two keys marked as no longer in the audience (the fixture removed her without re-sealing). The first
        // recipient is opened, as the desktop hook does — the details level is part of what the figure documents.
        await CaptureSealedDialogAsync(page, outDir, "action-inspect-seal", "[data-seal-recipient]", expandFirstPanel: true, "sealed-inspect");
    }

    private static async Task CaptureSealedDialogAsync(
        IPage page, string outDir, string menuTestId, string readySelector, bool expandFirstPanel, string name)
    {
        try
        {
            await DismissAnyDialogAsync(page);
            // A menu popover left open by an earlier attempt can intercept the row click below; close it and let
            // the dialog teardown settle before starting this figure (the English sealed-inspect capture timed out
            // at 60 s twice while the German pass, running after the same teardown, succeeded).
            if (await page.Locator(".mud-popover-open").CountAsync() > 0)
            {
                await page.Keyboard.PressAsync("Escape");
            }

            await page.WaitForTimeoutAsync(300);
            await page.Locator($".wb-tab[aria-label='{L("TabRepositories")}']").First.ClickAsync();
            await page.GetByText("Demo Repository").First.ClickAsync();
            var row = page.Locator("[data-pane='list'] .wb-list-row")
                .Filter(new() { HasText = SealedAudienceFixture.DocumentName }).First;
            await row.WaitForAsync(new() { Timeout = 15000 });

            await row.Locator("button").Last.ClickAsync();
            // Target the menu item by its data-test id, not the localized label: an English ellipsis/label change
            // must not be able to turn this into a 60 s click timeout, and the id is the stable contract.
            var item = page.Locator($".mud-popover-open [data-test='{menuTestId}']").First;
            await item.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15000 });
            await item.ClickAsync(new() { Timeout = 15000 });

            // The dialog BOX (title bar included), which is what the figure shows.
            var dialog = page.Locator(".mud-dialog").First;
            await dialog.WaitForAsync(new() { Timeout = 15000 });

            // Wait for the CONTENT, not just the dialog: shooting on open alone catches the spinner, which is how a
            // figure of "Loading…" would ship looking like the product.
            var ready = dialog.Locator(readySelector).First;
            await ready.WaitForAsync(new() { Timeout = 15000 });
            if (expandFirstPanel)
            {
                // Expand the first recipient through the DOM: a real pointer click can wait on an animation or an
                // overlapping element until the 60 s default, while the panel header itself is already there.
                await dialog.Locator(".mud-expand-panel-header").First.EvaluateAsync("el => el.click()");
                await page.WaitForTimeoutAsync(300);
            }

            await page.WaitForTimeoutAsync(600);
            await ShotDialogAsync(page, dialog, outDir, name);
        }
        catch (Exception e)
        {
            // A missing figure is better than a failed regeneration: the script also refreshes the other shots.
            Skipped.Add(name);
            Log.LogWarning("[web] {Name} skipped: {Reason}", name, e.Message.Replace('\n', ' '));
        }
        finally
        {
            try { await DismissAnyDialogAsync(page); }
            catch (Exception e) { Log.LogWarning("[web] could not close the {Name} dialog: {Reason}", name, e.Message.Replace('\n', ' ')); }
        }
    }

    // Opens the Devices dialog from the Repositories ribbon (#1970), so the shot shows what a user mounts from: the
    // user name and every server address, each with Copy, and the per-OS mount steps.
    //
    // This figure is load-bearing, not decorative. ADR 0560 accepts that those steps will go stale — they name OS
    // UI paths ("Go ▸ Connect to Server") that vendors rename, in four languages, with no test that can detect it —
    // and names *a screenshot in the manual* as the only realistic check. Without this capture that check does not
    // exist, and the ADR's accepted cost is one nobody is positioned to notice. Nothing is enrolled: a password is
    // shown once, in a hand-over of its own, and the figure needs the addresses and the steps, not a secret.
    private static async Task CaptureWebDavAsync(IPage page, string outDir)
    {
        try
        {
            await page.Locator($".wb-tab[aria-label='{L("TabRepositories")}']").First.ClickAsync();
            await page.Locator("[data-tour='action-webdav']").First.ClickAsync();
            var dialog = page.Locator(".mud-dialog").First;
            await dialog.WaitForAsync(new() { Timeout = 10000 });

            // The mount guidance is per DEVICE now (#2394): press Connect WebDAV on one that reaches files, and the
            // figure shows that device's connection — the address, the user name and the steps.
            await dialog.Locator("[data-test='device-connect-webdav']:not([disabled])").First.ClickAsync();

            // The steps sit below the server lines; scrolled into view, since they are what this figure is for.
            var steps = dialog.GetByText(L("WebDavHowToMount"));
            await steps.WaitForAsync(new() { Timeout = 15000 });
            await dialog.Locator(".wb-device-mount-steps").ScrollIntoViewIfNeededAsync();
            await page.WaitForTimeoutAsync(600);
            await NormalizeRunSpecificTextAsync(page);

            await ShotAsync(page, outDir, "webdav");
            await DismissAnyDialogAsync(page);
        }
        catch (Exception e)
        {
            // A missing figure is better than a failed regeneration: the script also refreshes 30 other shots.
            Skipped.Add("webdav");
            Log.LogWarning("[web] webdav skipped: {Reason}", e.Message.Split('\n')[0]);
        }
    }

    // Selects the demo offer — Demo Repository → Contracts → Alpenglas AG → "Offer 2026-022" (ADR 0502).
    //
    // Three captures need this exact document rather than any document: it is the only seeded one with TWO
    // versions, per-version comments, and a chat thread, which is what makes the versions, compare and chat
    // figures show the feature rather than an empty shell (#469).
    private static async Task SelectDemoOfferAsync(IPage page)
    {
        await page.Locator($".wb-tab[aria-label='{L("TabRepositories")}']").First.ClickAsync();
        await page.GetByText("Demo Repository").First.ClickAsync();
        var contracts = page.Locator(".wb-list-row").Filter(new() { HasText = "Contracts" });
        await contracts.First.WaitForAsync(new() { Timeout = 15000 });
        await contracts.First.DblClickAsync();
        var alpenglas = page.Locator(".wb-list-row").Filter(new() { HasText = "Alpenglas AG" });
        await alpenglas.First.WaitForAsync(new() { Timeout = 15000 });
        await alpenglas.First.DblClickAsync();
        var row = page.Locator(".wb-list-row").Filter(new() { HasText = "Offer 2026-022" });
        await row.First.WaitForAsync(new() { Timeout = 15000 });
        await row.First.ClickAsync();
    }

    // The "Versions" dialog on the demo offer: both revisions with their COMMENTS, which is the point of the
    // figure — a version list without comments is a list of timestamps, and the comment is what makes it a
    // history someone can read (#469).
    private static async Task CaptureVersionsAsync(IPage page, string outDir)
    {
        try
        {
            await SelectDemoOfferAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = L("RibbonVersions"), Exact = true }).First.ClickAsync();
            var dialog = page.Locator(".mud-dialog").First;
            await dialog.WaitForAsync(new() { Timeout = 10000 });

            // Wait for the rows themselves: shooting on dialog-open alone can catch it before the version list
            // has loaded, producing a figure of an empty dialog.
            await dialog.Locator("tbody tr").First.WaitForAsync(new() { Timeout = 15000 });
            await page.WaitForTimeoutAsync(600);
            await ShotAsync(page, outDir, "versions");
        }
        catch (Exception ex)
        {
            Skipped.Add("versions");
            Log.LogWarning("[web] versions skipped: {Reason}", ex.Message.Split('\n')[0]);
        }
        finally
        {
            try { await DismissAnyDialogAsync(page); }
            catch (Exception ex) { Log.LogWarning("[web] could not close the versions dialog: {Reason}", ex.Message.Split('\n')[0]); }
        }
    }

    // The per-document chat thread. Shot as the PANE rather than the whole window: at 1680px the chat is a 340px
    // column against a full workbench, so a page-wide figure would be a picture of everything else with the
    // subject in the corner (#469).
    private static async Task CaptureChatAsync(IPage page, string outDir)
    {
        try
        {
            await SelectDemoOfferAsync(page);
            var chat = page.Locator("[data-pane='chat']").First;
            await chat.WaitForAsync(new() { Timeout = 15000 });

            // The seeded thread — wait for a real message, not just the pane, so an empty thread cannot pass for
            // a captured one.
            await chat.Locator(".wb-chat-thread").First.WaitForAsync(new() { Timeout = 15000 });
            await page.WaitForTimeoutAsync(800);
            await chat.ScreenshotAsync(new LocatorScreenshotOptions { Path = Path.Combine(outDir, "web-chat.png") });
            Log.LogInformation("[web] chat → web-chat.png");
        }
        catch (Exception ex)
        {
            Skipped.Add("chat");
            Log.LogWarning("[web] chat skipped: {Reason}", ex.Message.Split('\n')[0]);
        }
    }

    // Opens the "Compare versions" dialog on the two-revision demo document ("Offer 2026-022", ADR 0502) and shots
    // the inline diff — the feature figure for the manual's versioning chapter.
    private static async Task CaptureVersionCompareAsync(IPage page, string outDir)
    {
        try
        {
            await SelectDemoOfferAsync(page);
            // From the row's ⋮ menu: the action left the details pane with the document's other actions (ADR 0970),
            // and the figure was skipped from then on (since 2026-10-24) while the manual kept the previous picture.
            var row = page.Locator("[data-pane='list'] .wb-list-row").Filter(new() { HasText = "Offer 2026-022" });
            await row.First.Locator("button").Last.ClickAsync();
            await page.Locator(".mud-popover-open .mud-menu-item").Filter(new() { HasText = L("MwCompareVersions") }).First.ClickAsync();
            var dialog = page.Locator(".mud-dialog");
            await dialog.First.WaitForAsync(new() { Timeout = 10000 });
            await dialog.GetByRole(AriaRole.Button, new() { Name = L("CompareButton"), Exact = true }).ClickAsync();

            // Wait for the DIFF, not for a duration. A fixed pause is a guess about how long the comparison
            // takes, and on the machine that regenerates the manual the guess was wrong: the published figure
            // for the versioning chapter was a dialog with a spinner in it, which is a picture of the feature
            // not having happened yet. The comparison is the only thing this figure exists to show, so its
            // absence must fail the step rather than be captured.
            await dialog.Locator("[data-testid='compare-diff']").WaitForAsync(new() { Timeout = 30000 });
            await ShotAsync(page, outDir, "version-compare");
        }
        catch (Exception ex)
        {
            Skipped.Add("version-compare");
            Log.LogWarning("[web] version-compare skipped: {Reason}", ex.Message);
        }
        finally
        {
            // Leave no modal behind. A dialog left open has a scrim that intercepts every subsequent click, so it
            // breaks whatever capture runs next — and because each step is individually guarded, the damage shows
            // up as the NEXT step mysteriously "skipped" rather than as a failure here. In the `finally` so it
            // still runs when the shot above threw half-way.
            //
            // Swallowed HERE specifically, even though DismissAnyDialogAsync throws by design: a throw out of a
            // `finally` would discard whatever exception was already on its way up from the try block, hiding the
            // real failure behind a cleanup one. The next step calls it again outside a finally, so a genuinely
            // stuck dialog still surfaces — just attributed to the step it actually breaks.
            try
            {
                await DismissAnyDialogAsync(page);
            }
            catch (Exception ex)
            {
                Log.LogWarning("[web] could not close the version-compare dialog: {Reason}", ex.Message);
            }
        }
    }

    // Closes any open MudBlazor dialog and waits for its scrim to go, because a scrim left behind intercepts
    // every subsequent click.
    //
    // Escape is tried first but is NOT enough: the version-compare dialog ignores it (it opts out of
    // close-on-escape and offers only its CLOSE button), so the scrim stayed and the next capture's very first
    // click timed out. Hence the fallback to the dialog's own close control, and hence this throws rather than
    // logging on failure — a capture that continues past an undismissed modal cannot do anything but fail
    // sixty seconds later, somewhere that looks unrelated.
    /// <summary>A FIXED certificate to paste into the recipient field, so the figure shows a real subject (#1588).</summary>
    /// <remarks>
    /// <para>
    /// Pinned, not generated. This used to mint a fresh self-signed certificate per capture, and a certificate's
    /// serial and thumbprint are random by construction — so <c>web-external-link-certificate.png</c> changed on
    /// every manual regeneration, a permanent churn that trains the release runbook's "look at every figure that
    /// moved" check into a formality. Masking the region was rejected: the PEM and the thumbprint are what the
    /// figure is FOR.
    /// </para>
    /// <para>
    /// The reason it was generated was wrong. Its comment said a committed certificate would expire and then be
    /// REFUSED by the validation the figure illustrates — but <c>RecipientCertificate.Validate</c> deliberately does
    /// not check expiry. This one is valid until 2126 anyway, so nothing about it ever changes. PUBLIC material
    /// only: it was minted once with <c>openssl req -x509 … -set_serial 0x1588 -days 36500</c> and its private key
    /// was discarded, so it encrypts to nobody who could decrypt.
    /// </para>
    /// </remarks>
    private static string SampleRecipientCertificatePem() =>
        """
        -----BEGIN CERTIFICATE-----
        MIIDGjCCAgKgAwIBAgICFYgwDQYJKoZIhvcNAQELBQAwNTEbMBkGA1UEAwwSQXVk
        aXRvciAoZXh0ZXJuYWwpMRYwFAYDVQQKDA1FeGFtcGxlIEF1ZGl0MCAXDTI2MTAw
        NTEyMjQ1NVoYDzIxMjYwOTExMTIyNDU1WjA1MRswGQYDVQQDDBJBdWRpdG9yIChl
        eHRlcm5hbCkxFjAUBgNVBAoMDUV4YW1wbGUgQXVkaXQwggEiMA0GCSqGSIb3DQEB
        AQUAA4IBDwAwggEKAoIBAQCnmDx2IpmHb7/ab7Gf6xlLNW7yKUoIeA3P3Wj0o3P/
        2LQLzy1AthlPpFyo6MR1hDOsvvqc99fuZpkT0T/cIR84LoO3eQPo9xceeypyOTFD
        XrVYJul3P6jUXDNK4Xcq/eYy+Q6IBasT6XCAipCXSJMw38bOvS67+MZqKdzK+AaI
        y7eYAf39gfHbFKzEPtKSDaVGK9DhbdXIp32JpL3rMqlTPzHTQQbVyJv8Xb+aP1AQ
        enDR7JiyNQOs9mHoE29auDI84oyh34JjUfFg3mfzq7SjhaAJ3L9NgKrx+qd2tMWG
        Pedm9nuYnYFPAFDOoivUHFI2GiDIq/8cFOpzknKolht/AgMBAAGjMjAwMB0GA1Ud
        DgQWBBT8BoWu3gFxPR3YxMtP5s2ZBzqoljAPBgNVHRMBAf8EBTADAQH/MA0GCSqG
        SIb3DQEBCwUAA4IBAQAq4k7ttYgQ2Yz8l061POGSLa38QV7r7Pd+GVvJDyAYkSu1
        p6vWcZtAKkPm/g6X/97+SExKc6H56JrDgUPNsaVqx6oBYoKYrOyd0aNaEDGPg8/q
        3utnkLgox9JOOsu2zbOcloiw4CPAezVJOk0zxMRBCAJEOBRW6PQ4AFBw8al+KyG5
        InEHjymLXgzKpIF2U3aolcm0okjRvvNUKZKfituKInCcJTeBmQKP44asSd0d6t2b
        8wmzaSbfOH8Lpkjz/TnDqPePekyITNYtmB4lypfwHshJmQtuets2hs8a5LrLx0h3
        b3z80yLsLikJdpXxSDJDJw5sTbOWWHX5PHSgSEzr
        -----END CERTIFICATE-----
        """;

    private static async Task DismissAnyDialogAsync(IPage page)
    {
        var scrim = page.Locator(".mud-overlay-scrim");
        if (await scrim.CountAsync() == 0)
        {
            return;
        }

        await page.Keyboard.PressAsync("Escape");
        if (await WaitForScrimGoneAsync(scrim, 2000))
        {
            return;
        }

        // Any button whose label reads as a dismissal — Close on most dialogs, Cancel on the editing ones.
        var close = page.Locator(".mud-dialog button").Filter(new() { HasTextRegex = CloseButtonRegex() });
        if (await close.CountAsync() > 0)
        {
            await close.Last.ClickAsync();
            if (await WaitForScrimGoneAsync(scrim, 5000))
            {
                return;
            }
        }

        throw new InvalidOperationException(
            "a dialog is still open and its scrim will block every later click — neither Escape nor a Close/Cancel button dismissed it");
    }

    private static async Task<bool> WaitForScrimGoneAsync(ILocator scrim, float timeout)
    {
        try
        {
            await scrim.First.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = timeout });
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (PlaywrightException)
        {
            return true; // the element went away between the count and the wait — which is the outcome we wanted
        }
    }

    private static Regex CloseButtonRegex() =>
        new($"^(close|cancel|{Regex.Escape(L("Close"))}|{Regex.Escape(L("Cancel"))})$", RegexOptions.IgnoreCase);

    // The external-links figures for the manual's "Sharing outside Alcifra" chapter (issue #406, ADR 0546):
    // the per-document dialog at the moment the URL is shown, the cross-document list, and the anonymous landing
    // page a recipient sees.
    //
    // The link is CREATED here rather than reusing the seeded demo one, for two reasons. The create dialog reveals
    // the URL exactly once, at creation — that is the feature's central safety property and the thing the figure
    // has to show, and no listing can be made to display it. And the seeded token is derived from a fixed string
    // in the demo seed; re-deriving it here would duplicate the crypto in a project that deliberately does not
    // link the API assembly (ReferenceOutputAssembly=false), so the two copies could silently drift apart.
    private static async Task CaptureExternalLinksAsync(IBrowserContext context, IPage page, string outDir)
    {
        // Named steps, so a failure says WHERE. Without this the guard below reports only "Timeout 60000ms
        // exceeded" plus a scrolling log, which cannot distinguish "the button is missing" from "the document was
        // never selected" — three ten-minute capture runs went into that ambiguity.
        var step = "start";
        try
        {
            // Belt and braces: the previous step now tidies up after itself, but this must not silently break
            // again if some future capture is inserted before it and forgets.
            await DismissAnyDialogAsync(page);

            step = "open the Repositories tab";
            await page.Locator($".wb-tab[aria-label='{L("TabRepositories")}']").First.ClickAsync();
            step = "select the Demo Repository root";
            await page.GetByText("Demo Repository").First.ClickAsync();
            // Contracts → Seewelle Telecom → the service agreement (the same document the demo seed shares).
            foreach (var folder in new[] { "Contracts", "Seewelle Telecom" })
            {
                step = $"drill into '{folder}'";
                var row = page.Locator(".wb-list-row").Filter(new() { HasText = folder });
                await row.First.WaitForAsync(new() { Timeout = 15000 });
                await row.First.DblClickAsync();
            }

            step = "select the service-agreement document";
            var doc = page.Locator(".wb-list-row").Filter(new() { HasText = "service agreement" });
            await doc.First.WaitForAsync(new() { Timeout = 15000 });
            await doc.First.ClickAsync();

            // The link icon sits in the detail header, and only when the API advertises the rel — so its absence
            // here would mean the right or the tenant switch is off, not that the selector is wrong.
            // The ribbon's Share by link (data-doc-action, the same in every language). It was a details-pane button
            // "External links…" until the document's actions left that pane (ADR 0970), and from then until this
            // change every external-link figure shipped its previous picture, with no warning at all.
            step = "open the External links dialog";
            await page.Locator(".wb-ribbon [data-doc-action='share']").First.ClickAsync();
            var dialog = page.Locator(".mud-dialog").First;
            await dialog.WaitForAsync(new() { Timeout = 10000 });

            // THE CERTIFICATE FIELD, shot before anything is created (#1395). The form — expiry, uses, recipient
            // certificate — is what the dialog shows until the primary button is pressed, so this figure and the
            // one below are two different states of the same dialog rather than two dialogs.
            //
            // The subject and fingerprint the field describes back are the sharer's only check that they are
            // addressing the person they meant, which is what the figure has to show — an empty field would be a
            // picture of a text box.
            step = "describe a recipient certificate";
            var recipient = SampleRecipientCertificatePem();
            await dialog.GetByLabel(L("ExtLinkRecipientCert")).FillAsync(recipient);

            // Wait for the SERVER's answer, not a fixed pause: the description is fetched (this runtime cannot
            // parse an X.509 certificate at all), so shooting too early would produce a figure of the field with
            // no description — the one thing it exists to show.
            step = "wait for the certificate description";
            await dialog.GetByText("CN=Auditor", new() { Exact = false }).First.WaitForAsync(new() { Timeout = 15000 });

            // Scrolled back to the top: filling a textarea leaves the caret at the END, so the figure would
            // otherwise open on the base64 tail and the "-----END CERTIFICATE-----" line — a picture of noise,
            // where the reader needs to recognise the shape of what they are being asked to paste.
            await dialog.Locator("textarea").First.EvaluateAsync("el => el.scrollTop = 0");
            await page.WaitForTimeoutAsync(400);
            await ShotAsync(page, outDir, "external-link-certificate");

            // CLEARED before creating, deliberately. Leaving it would make the next figure an enveloped link and
            // the landing-page figure a .p7m download — quietly changing two figures that document the ordinary
            // case, with nothing in their filenames to say so.
            step = "clear the certificate field";
            await dialog.GetByLabel(L("ExtLinkRecipientCert")).FillAsync(string.Empty);
            await page.WaitForTimeoutAsync(300);

            step = "click Create external link";
            await dialog.GetByRole(AriaRole.Button, new() { Name = L("ExtLinkCreate") }).ClickAsync();

            // Wait for the one-shot reveal itself rather than a fixed pause: shooting before it renders would
            // produce a figure of the empty form, with nothing in the filename to say so.
            //
            // NOT `input[readonly].First` — the date picker renders a read-only input too, so that would have
            // quietly screenshotted the right thing while reading the wrong value into `url`, and the landing-page
            // shot would then have navigated to a date.
            step = "wait for the one-shot URL reveal";
            await dialog.GetByText(L("ExtLinkShownOnce")).WaitForAsync(new() { Timeout = 15000 });
            var url = await dialog.Locator("input").EvaluateAllAsync<string>(
                "els => { const f = els.find(e => (e.value || '').startsWith('http')); return f ? f.value : ''; }");
            await page.WaitForTimeoutAsync(600);
            await NormalizeRunSpecificTextAsync(page);
            await ShotAsync(page, outDir, "external-link-create");

            await DismissAnyDialogAsync(page);

            // The cross-document list: every live link this user has shared, with Go to / Show / Revoke per row.
            step = "open My external links";
            await page.GetByRole(AriaRole.Button, new() { Name = L("ExtLinkMyLinks") }).First.ClickAsync();
            await page.Locator(".mud-dialog tbody tr").First.WaitForAsync(new() { Timeout = 15000 });
            await page.WaitForTimeoutAsync(600);
            await ShotAsync(page, outDir, "external-links-list");
            await DismissAnyDialogAsync(page);

            // The recipient's view, in a SEPARATE context with no session — the whole point of the page is that it
            // works for someone with no account, and shooting it from the logged-in page would not prove that.
            if (!string.IsNullOrWhiteSpace(url))
            {
                var anon = await context.Browser!.NewContextAsync(new BrowserNewContextOptions
                {
                    Locale = Locale,
                    ViewportSize = new ViewportSize { Width = ViewportWidth, Height = ViewportHeight },
                    ColorScheme = ColorScheme.Light,
                    // As the main context: pin the zone the client formats timestamps in.
                    TimezoneId = "UTC",
                });
                var anonPage = await anon.NewPageAsync();
                await anonPage.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                await anonPage.WaitForTimeoutAsync(1200);
                await ShotAsync(anonPage, outDir, "external-link-landing");
                await anon.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            // First line only: Playwright appends a long call log that buries the step name.
            Log.LogWarning("[web] external-links FAILED at step '{Step}': {Reason}", step, ex.Message.Split('\n')[0]);
            // Counted like any skipped figure, so the run's closing NOT REGENERATED line names it: this failure once
            // printed only the line above, and four figures went stale unnoticed.
            Skipped.Add("external-links");
            try
            {
                var dump = Path.Combine(Path.GetTempPath(), "manual-capture-external-links-failure.png");
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = dump });
                Log.LogWarning("[web] state at failure → {Dump}", dump);
            }
            catch { /* diagnostics are best-effort */ }
        }
    }

    // Screen-specific interactions that populate a tab with real content before the shot, so the web figures aren't
    // empty "nothing selected" states. Driven off the demo seed (ADR 0214): Demo Repository → Contracts →
    // Alpenglas AG → the "Invoice AG-2026-031" document. Best-effort — a failure here shouldn't abort the whole
    // capture, so each block is
    // guarded (the tab still gets shot in its default state).
    private static async Task EnrichAsync(IPage page, string name)
    {
        try
        {
            switch (name)
            {
                case "repositories":
                    // The seeded invoice fills the detail + preview panes (its PDF renders via pdf.js, with the
                    // seeded highlight + sticky note on it).
                    await SelectInvoiceAsync(page);
                    // The chat pane fills asynchronously after the detail — one run shot the seeded thread,
                    // the next "No messages yet" (#832). The administrator's seeded reply on the invoice is the anchor.
                    await page.Locator("[data-pane='chat']").GetByText("version 2 of the offer has six").First.WaitForAsync(new() { Timeout = 15000 });
                    await page.WaitForTimeoutAsync(2000);
                    break;

                case "search":
                    // Prefer a distinctive content-only term from the invoice's line items (proves full-text search
                    // finds it by content); fall back to the document name if the async index isn't ready yet.
                    var input = page.GetByPlaceholder(L("SearchPlaceholder"));
                    var results = page.Locator(".wb-search-results .wb-list-row");
                    if (!await TrySearchAsync(page, input, results, "Wolframcarbid", attempts: 10))
                    {
                        await TrySearchAsync(page, input, results, "Invoice", attempts: 3);
                    }

                    await page.WaitForTimeoutAsync(800);
                    break;
            }
        }
        catch (Exception ex)
        {
            Skipped.Add($"enrich:{name}");
            Log.LogWarning("[web] enrich '{Name}' skipped: {Reason}", name, ex.Message);
        }
    }

    // Types a query and submits, retrying until a result row appears (content indexing is async). Returns whether
    // a result showed up within the attempt budget.
    private static async Task<bool> TrySearchAsync(IPage page, ILocator input, ILocator results, string term, int attempts)
    {
        for (var i = 0; i < attempts; i++)
        {
            await input.FillAsync(term);
            await input.PressAsync("Enter");
            try
            {
                await results.First.WaitForAsync(new() { Timeout = 2000 });
                return true;
            }
            catch
            {
                await page.WaitForTimeoutAsync(500);
            }
        }

        return false;
    }

    // Freezes every CSS animation and transition (#832): a MudBlazor ripple or fade caught mid-flight is a
    // different alpha value per run, and four figures churned on nothing else. Elements jump straight to
    // their settled state, which is also the state a figure should show.
    private static async Task FreezeMotionAsync(IPage page) =>
        await page.AddStyleTagAsync(new()
        {
            Content =
            "*, *::before, *::after { animation: none !important; transition: none !important; }"
            // The icon-button hover/focus circle is a composited overlay whose alpha blend lands ±1/255
            // differently per run (the tablet figure churned by exactly that, 372 pixels of it). An idle
            // figure has no pointer on it, so the circle is not content — suppress it for shots.
            + " .mud-icon-button:hover, .mud-icon-button:focus, .mud-icon-button:focus-visible { background-color: transparent !important; }"
            + " .mud-ripple::after, .mud-ripple-icon::after { display: none !important; }"
        });

    // Rewrites the run-specific values a figure must not depend on (#832): the app's ephemeral port becomes
    // the documented compose port, and freshly-minted secrets (the WebDAV password, an external link's token)
    // become fixed representative ones. The flows still RUN for real — only the displayed secret is replaced,
    // which is also one secret fewer printed in a public PDF. Same licence as the desktop harness's synthetic
    // admits list: the figure documents how the dialog RENDERS, not which random value this boot produced.
    private static async Task NormalizeRunSpecificTextAsync(IPage page) =>
        await page.EvaluateAsync(@"() => {
            const fixText = s => s
                .replace(/\/\/localhost:\d+/g, '//localhost:8080')
                .replace(/\b[0-9a-f]{24,}\b/g, '2fd4e1c67a2d28fced849ee1bb76e739')
                .replace(/(external-links\/)[A-Za-z0-9_-]{8,}/g, '$1wG2tP8rXo4kQhN0yLzB5aA');
            const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
            for (let n = walker.nextNode(); n; n = walker.nextNode()) {
                const v = fixText(n.nodeValue || '');
                if (v !== n.nodeValue) { n.nodeValue = v; }
            }
            for (const i of document.querySelectorAll('input')) {
                const v = fixText(i.value || '');
                if (v !== i.value) { i.value = v; }
            }
        }");

    // The strict tenant's document in the WEB client (#2590): the browser cannot open the envelope, so the preview
    // says so and the rest of the workbench stays usable — the metadata-only side of the desktop strict-read figure.
    // Bespoke like the sealed dialogs: it logs in as the strict tenant's own administrator, not the demo admin.
    private static async Task CaptureStrictWebAsync(IBrowser browser, string baseUrl, ECDsa vendorKey, string outDir)
    {
        StrictCaptureFixture.Setup? strict = null;
        try
        {
            strict = await StrictCaptureFixture.EnsureAsync(baseUrl, vendorKey, Log);

            await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                Locale = Locale,
                ViewportSize = new ViewportSize { Width = ViewportWidth, Height = ViewportHeight },
                ColorScheme = ColorScheme.Light,
                TimezoneId = "UTC",
            });
            await context.AddInitScriptAsync("try { localStorage.setItem('sa.desktopClientNoticeDismissed', '1'); } catch (e) { }");
            await ChooseLanguageAsync(context);
            var page = await context.NewPageAsync();
            page.SetDefaultTimeout(60000);
            page.Console += (_, msg) => { if (msg.Type == "error") Log.LogWarning("[web] strict console error: {Text}", msg.Text); };
            page.PageError += (_, err) => Log.LogWarning("[web] strict page error: {Text}", err);

            await page.GotoAsync(baseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await page.GetByText(global::Alcifra.Localization.Strings.ProductName).First.WaitForAsync();
            await page.GetByText(LoginRegex()).First.WaitForAsync();
            await LoginAndSettleBadgeAsync(page, strict.AdminEmail, strict.AdminPassword, StrictCaptureFixture.AdminDisplayName);

            await page.Locator(".wb-tabs").First.WaitForAsync();
            await page.Locator($".wb-tab[aria-label='{L("TabRepositories")}']").First.ClickAsync();
            await page.WaitForTimeoutAsync(800);

            var repository = page.Locator("[data-pane='tree'] .mud-treeview-item-content")
                .Filter(new() { HasText = StrictCaptureFixture.RepositoryName }).First;
            await repository.WaitForAsync(new() { Timeout = 15000 });
            await repository.ClickAsync();

            var row = page.Locator("[data-pane='list'] .wb-list-row")
                .Filter(new() { HasText = StrictCaptureFixture.DocumentName }).First;
            await row.WaitForAsync(new() { Timeout = 15000 });
            await row.ClickAsync();

            // The preview's sealed state is the subject; wait for the worded refusal, not for a pause. Shot as the
            // PANE, like the chat figure: the workbench's details and chat beside it carry the capture run's real
            // clock and would churn on every regeneration, while the sealed message is the whole point.
            await page.GetByText(L("PreviewEnvelopedUseDesktop")).First.WaitForAsync(new() { Timeout = 30000 });
            await page.WaitForTimeoutAsync(500);
            await ShotDialogAsync(page, page.Locator("[data-pane='preview']").First, outDir, "strict-sealed");
        }
        catch (Exception ex)
        {
            Skipped.Add("strict-sealed");
            Log.LogWarning("[web] strict-sealed skipped: {Reason}", ex.Message.Split('\n')[0]);
        }
        finally
        {
            if (strict is not null)
            {
                StrictCaptureFixture.Cleanup(strict);
            }
        }
    }

    private static async Task LoginAsync(IPage page) =>
        await LoginAsync(page, SelfHostedApp.AdminEmail, SelfHostedApp.AdminPassword, SelfHostedApp.AdminDisplayName);

    private static async Task LoginAsync(IPage page, string email, string password, string displayName)
    {
        await page.GetByText(LoginRegex()).First.ClickAsync();
        await page.WaitForSelectorAsync("input[name='Email'], input[type='email']");
        await page.FillAsync("input[name='Email'], input[type='email']", email);
        await page.FillAsync("input[name='Password'], input[type='password']", password);
        await page.ClickAsync("button[type='submit'], input[type='submit']");
        // Back in the SPA, authenticated — the display name shows in the app bar.
        await page.Locator(".wb-appbar").GetByText(displayName).WaitForAsync();

        // Every logged-in page — main, touch tiers — renders motion-free (#832) (and the strict web figure).
        await FreezeMotionAsync(page);
    }

    /// <summary>Logs in, then waits for the unread-count fetch that decides whether the bell shows a badge.</summary>
    /// <remarks>
    /// #868: that fetch lands during MainLayout's init, AFTER login, so a screenshot taken before it produced a
    /// bell without a badge and one taken after produced a bell with one — the same figure, two bytes, no code
    /// change between them. Both responsive and desktop passes go through here so neither can drift alone.
    /// </remarks>
    private static async Task LoginAndSettleBadgeAsync(IPage page) =>
        await LoginAndSettleBadgeAsync(page, SelfHostedApp.AdminEmail, SelfHostedApp.AdminPassword, SelfHostedApp.AdminDisplayName);

    private static async Task LoginAndSettleBadgeAsync(IPage page, string email, string password, string displayName)
    {
        var unreadCount = page.WaitForResponseAsync(
            r => r.Url.Contains("/api/notifications/unread-count", StringComparison.Ordinal),
            new PageWaitForResponseOptions { Timeout = 15000 });

        await LoginAsync(page, email, password, displayName);

        try
        {
            await unreadCount;
        }
        catch (TimeoutException)
        {
            Log.LogWarning("[web] the unread-count fetch never arrived — figures may show the pre-badge state");
        }

        // …and one render tick, so the badge has actually painted once the count is in.
        await page.WaitForTimeoutAsync(300);
    }

    private static async Task ShotAsync(IPage page, string outDir, string name)
    {
        await PrepareShotAsync(page);
        var path = Path.Combine(outDir, $"web-{name}.png");
        await page.ScreenshotAsync(new PageScreenshotOptions { Path = path });
        Log.LogInformation("[web] {Name} → {File}", name, Path.GetFileName(path));
    }

    // A DIALOG as the figure (#2314): the dialog is the subject, and a full workbench at half the text width —
    // where the manual's web+desktop pairs put it — would leave its text too small to read.
    private static async Task ShotDialogAsync(IPage page, ILocator dialog, string outDir, string name)
    {
        await PrepareShotAsync(page);
        var path = Path.Combine(outDir, $"web-{name}.png");
        await dialog.ScreenshotAsync(new LocatorScreenshotOptions { Path = path });
        Log.LogInformation("[web] {Name} → {File}", name, Path.GetFileName(path));
    }

    private static async Task PrepareShotAsync(IPage page)
    {
        // Drop focus and park the pointer before every shot (#832): where focus and the mouse happen to
        // rest after the setup clicks is a race — a focus ring, a blinking caret, or a hover tint that wins
        // it in one run and loses it in the next is a byte-difference with nothing behind it (the webdav
        // figure churned by exactly a button's hover edges after the dialog relayouted under the pointer).
        // The figures document content, not the pointer's history.
        await page.EvaluateAsync("() => { const a = document.activeElement; if (a && a !== document.body) { a.blur(); } }");
        await page.Mouse.MoveAsync(0, 0);
        // Defensive: reset any horizontal scroll so every shot frames the workbench from the left.
        await page.EvaluateAsync("() => { window.scrollTo(0, 0); document.querySelectorAll('.wb, [data-pane]').forEach(e => e.scrollLeft = 0); }");
        // A transient toast is the same class of race as focus and hover above, and it is worse: it does not
        // shift a few pixels, it COVERS the thing being documented. A previous cut regenerated
        // web-tablet-portrait.png with a "Review overdue" workflow reminder sitting across the ribbon, hiding
        // Refresh / WebDAV / My external links — a defaced figure that would have shipped in the manual with
        // nothing failing. Which notifications happen to fire while the app is being photographed is not
        // something the figures document, so keep them out of the shot.
        //
        // HIDE them, never remove them (#2465/#2570's root cause, proven 2026-12-11): a snackbar is a
        // BLAZOR-RENDERED node, and removing it behind the renderer's back wedges the renderer the moment the
        // toast's own dismissal timer re-renders it — "TypeError: Cannot read properties of null (reading
        // 'removeChild')", then the error bar intercepts every later click. The diagnostic that proved it: three
        // snackbar nodes were removed at the annotations-session shot and the annotations-sign shot crashed
        // immediately after. `display:none` keeps the renderer's tree consistent and still keeps toasts out of
        // every figure.
        var hidden = await page.EvaluateAsync<int>("""
            () => {
                const nodes = document.querySelectorAll('.mud-snackbar, .mud-snackbar-container');
                if (!document.getElementById('wb-capture-hide-toasts')) {
                    const s = document.createElement('style');
                    s.id = 'wb-capture-hide-toasts';
                    s.textContent = '.mud-snackbar, .mud-snackbar-container { display: none !important; }';
                    document.head.appendChild(s);
                }
                return nodes.length;
            }
            """);
        if (hidden > 0)
        {
            Log.LogWarning("[web] shot preparation hid {Count} live snackbar node(s) — a toast is never part of a figure", hidden);
        }
    }

    private static Regex LoginRegex() => new($"^(log ?in|{Regex.Escape(L("LogonLogin"))})$", RegexOptions.IgnoreCase);
}
