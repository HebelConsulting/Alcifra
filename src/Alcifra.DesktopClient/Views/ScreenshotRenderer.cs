using System.Globalization;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.LogicalTree;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// Renders the MAIN WINDOW to a PNG for <c>--screenshot</c> and its variants — the tab selectors
/// (<c>--search</c>, <c>--inbox</c>, <c>--audit</c>, …) and the modifiers (<c>--demo</c>, <c>--dark</c>,
/// <c>--narrow</c>, <c>--menu</c>, <c>--marked</c>, …).
/// </summary>
/// <remarks>
/// <para>
/// A native GUI needs a display, so these captures stand in for looking at the app (CLAUDE.md, "Headless
/// verification hooks"). They are the only way to answer "does this LOOK right" without one, which is a
/// different question from "does it exist" — a control drawn with an unresolved brush is present, bound and
/// invisible.
/// </para>
/// <para>
/// The logon and server-manager windows are NOT here — they render in <see cref="WindowShots"/>, which owns
/// <c>--logon-screenshot</c> and <c>--servers-screenshot</c>. This summary claimed them when it was first
/// written, from the flag list rather than from the code; they had been a separate class for some time.
/// </para>
/// <para>
/// Extracted from <c>Program</c> because rendering a screen is not dispatching a command line. Program.cs was
/// over the 1000-line limit precisely because every hook's BODY lived in it, and the two fat ones — this and
/// <see cref="Services.ApiClientChecks"/> — were two thirds of the excess. Its ceiling note had said so since
/// the file re-entered the debt list.
/// </para>
/// </remarks>
internal static class ScreenshotRenderer
{
    /// <summary>
    /// Renders the workbench from a RUNNING app (#1358): <c>--live-screenshot &lt;out&gt; &lt;baseUrl&gt; &lt;token&gt;</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The published manual's figure comes from here; <see cref="Render"/>'s fixture path stays as the PR gate's
    /// Docker-free render smoke. Both produce a PNG of the same screen, and only one of them can be wrong about
    /// what the product does.
    /// </para>
    /// <para>
    /// <b>It pumps rather than awaits, and that is forced.</b> The selection that loads the detail, preview and
    /// comment thread is a property-changed hook firing through <c>Safe.Fire</c> — a setter cannot be awaited —
    /// so there is no Task to wait on. So: run the dispatcher, ask the view-model whether the panes arrived, and
    /// FAIL on timeout rather than capturing a half-loaded screen. A figure of a spinner is worse than no
    /// figure, because it looks like the product.
    /// </para>
    /// </remarks>
    internal static void RenderLive(string path, string baseUrl, string accessToken, string screen)
    {
        if (screen is "sealed-audience" or "sealed-inspect")
        {
            RenderSealedLive(path, baseUrl, accessToken, screen);
            return;
        }

        if (screen == "strict-files-refused")
        {
            RenderStrictFilesRefusedLive(path, baseUrl, accessToken);
            return;
        }

        var window = OpenLive(baseUrl, accessToken, screen);
        var frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException(
                "The headless platform produced no frame, so no figure was written. A capture that silently "
                + "wrote nothing is how a stale PNG ships (the skipped-capture lesson).");

        frame.Save(path);
        DesktopLog.Info("live capture → {Path}", path);
    }

    /// <summary>
    /// Renders FRAMES of a live screen for the video pipeline (owner decision 2026-11-30: the desktop is filmed
    /// too): <c>--live-screenshot &lt;dir&gt; … --frames &lt;seconds&gt; &lt;fps&gt;</c> writes frame-0001.png… into
    /// the directory, the render timer advanced between frames so transitions move.
    /// </summary>
    internal static void RenderLiveFrames(
        string dir, string baseUrl, string accessToken, string screen, int seconds, int fps)
    {
        Directory.CreateDirectory(dir);

        // The strict film's two dialog scenes (#2590) are windows of their own — the refusal dialog reads the
        // tenant's answer from the server, the card PIN prompt draws the invented card the sealed figure names —
        // so each is built exactly as its figure builds it and filmed as frames of that window.
        if (screen == "strict-files-refused")
        {
            WriteFrames(StrictFilesRefusedDialog(baseUrl, accessToken), dir, seconds, fps);
            return;
        }

        if (screen == "strict-pin")
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            WriteFrames(WindowShots.OfficeCardPinDialog(), dir, seconds, fps);
            return;
        }

        WriteFrames(OpenLive(baseUrl, accessToken, screen), dir, seconds, fps);
    }

    /// <summary>Writes one window's frame sequence (frame-0001.png…), the render timer advanced between frames.</summary>
    private static void WriteFrames(Window window, string dir, int seconds, int fps)
    {
        if (!window.IsVisible)
        {
            window.Show();
        }

        var total = Math.Max(1, seconds * fps);
        for (var i = 0; i < total; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(60);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var frame = window.CaptureRenderedFrame()
                ?? throw new InvalidOperationException(
                    "The headless platform produced no frame, so no frames were written.");

            frame.Save(Path.Combine(dir, $"frame-{i + 1:0000}.png"));
            Thread.Sleep(Math.Max(1, 1000 / Math.Max(1, fps)));
        }

        DesktopLog.Info("live frames → {Dir} ({Count} frames)", dir, total);
    }

    /// <summary>The <c>--live-screenshot</c> dispatcher: a frame sequence when <c>--frames</c> rides along.</summary>
    internal static void RenderLiveOrFrames(
        string output, string baseUrl, string accessToken, string screen, string[] args)
    {
        var frames = Array.IndexOf(args, "--frames");
        if (frames >= 0 && frames + 2 < args.Length
            && int.TryParse(args[frames + 1], out var seconds) && int.TryParse(args[frames + 2], out var fps))
        {
            RenderLiveFrames(output, baseUrl, accessToken, screen, seconds, fps);
            return;
        }

        RenderLive(output, baseUrl, accessToken, screen);
    }

    /// <summary>Boots the app headlessly, navigates a NON-sealed live screen, and shows its window frame-ready.</summary>
    private static MainWindow OpenLive(string baseUrl, string accessToken, string screen)
    {
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .WithBrandFont()
            .SetupWithoutStarting();

        // Every per-area client reads this (ApiCore), so it must be set before the first one is constructed.
        DesktopClientOptions.ApiBaseUrl = baseUrl.TrimEnd('/');

        var viewModel = new MainWindowViewModel();

        // Each live screen is a (navigate, ready-when) PAIR, and they are chosen together on purpose: the
        // readiness predicate must name every pane that screen's figure shows, which only whoever wrote the
        // navigation knows. Splitting them — a shared "loaded" flag, say — is how the first live figure came
        // to publish a preview pane reading "Loading…" while passing its own check.
        var (navigate, ready, what) = screen switch
        {
            "workbench" => (viewModel.PopulateWorkbenchFromLiveAppAsync(accessToken),
                (Func<bool>)(() => viewModel.LiveShotPanesArrived),
                $"the detail pane to show '{MainWindowViewModel.LiveShotDocument}'"),
            "users" => (viewModel.PopulateUsersFromLiveAppAsync(accessToken),
                () => viewModel.LiveShotUsersArrived,
                "the principal list and the rights matrix beside it"),
            "tenant" => (viewModel.PopulateTenantFromLiveAppAsync(accessToken),
                () => viewModel.LiveShotTenantArrived,
                "the tenant settings and their reference card"),
            "contacts" => (viewModel.PopulateContactsFromLiveAppAsync(accessToken),
                () => viewModel.LiveShotContactsArrived,
                "the contact list and the selected contact's detail"),
            "strict-read" => (viewModel.PopulateStrictDocumentFromLiveAppAsync(accessToken),
                () => viewModel.LiveShotStrictReadArrived,
                $"the strict tenant's document '{MainWindowViewModel.LiveShotStrictDocument}' and its opened envelope"),
            "strict-sealed" => (viewModel.PopulateStrictDocumentFromLiveAppAsync(accessToken),
                () => viewModel.LiveShotStrictSealedArrived,
                $"the sealed preview for '{MainWindowViewModel.LiveShotStrictDocument}' with no reader key"),
            "strict-passwords" => (viewModel.PopulateStrictPasswordsFromLiveAppAsync(accessToken),
                () => viewModel.LiveShotStrictPasswordsArrived,
                $"the strict tenant's password entry '{MainWindowViewModel.LiveShotStrictPasswordEntry}' opened with the capture key"),
            "office-preview" => (viewModel.PopulateOfficePreviewFromLiveAppAsync(accessToken),
                () => viewModel.LiveShotOfficePreviewArrived,
                $"the office document '{MainWindowViewModel.LiveShotOfficePreviewDocument}' previewed by quick look"),
            _ => throw new ArgumentException(
                $"No live capture is defined for the screen '{screen}'. A screen classified Capture.Live in "
                + "Screens.cs needs its navigate/ready pair here — the classification and this switch move "
                + "together, which is why an unknown name throws rather than falling back to the workbench.",
                nameof(screen)),
        };

        PumpUntil(navigate, TimeSpan.FromMinutes(2), $"signing in and reaching the {screen} screen");

        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // The selection's own loads land after the first arrange, so the wait is here rather than before Show():
        // the panes have to be populated AND laid out before the frame is worth anything.
        PumpUntil(ready, TimeSpan.FromMinutes(2), what);
        return window;
    }

    /// <summary>Renders one of the sealed document's dialogs from the live app: boot, the one navigation, the dialog.</summary>
    private static void RenderSealedLive(string path, string baseUrl, string accessToken, string screen)
    {
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .WithBrandFont()
            .SetupWithoutStarting();

        DesktopClientOptions.ApiBaseUrl = baseUrl.TrimEnd('/');
        var viewModel = new MainWindowViewModel();

        // Both dialogs select the same document; what they show comes from its details' own links.
        var (navigate, ready, what) = (viewModel.PopulateSealedDocumentFromLiveAppAsync(accessToken),
            (Func<bool>)(() => viewModel.LiveShotSealedDocumentArrived),
            $"the details of '{MainWindowViewModel.LiveShotSealedDocument}'");

        PumpUntil(navigate, TimeSpan.FromMinutes(2), $"signing in and reaching the {screen} screen");
        PumpUntil(ready, TimeSpan.FromMinutes(2), what);
        CaptureSealedDialog(viewModel, screen, path);
    }

    /// <summary>
    /// Renders the strict tenant's device dialog (#2590, ADR 0829): the server's own <c>FilesAvailable</c> answer
    /// decides whether the files switch is locked, so the figure shows the refusal only where the server refuses it.
    /// </summary>
    private static void RenderStrictFilesRefusedLive(string path, string baseUrl, string accessToken) =>
        CaptureDialog(StrictFilesRefusedDialog(baseUrl, accessToken), path);

    /// <summary>
    /// Builds the strict tenant's device dialog (#2590, ADR 0829): the server's own <c>FilesAvailable</c> answer
    /// decides whether the files switch is locked, so the figure (and the film's frames) show the refusal only where
    /// the server refuses it.
    /// </summary>
    private static DeviceEditDialog StrictFilesRefusedDialog(string baseUrl, string accessToken)
    {
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .WithBrandFont()
            .SetupWithoutStarting();

        DesktopClientOptions.ApiBaseUrl = baseUrl.TrimEnd('/');
        var loading = new AlcifraApiClient(accessToken).Devices.GetAsync();
        PumpUntil(loading, TimeSpan.FromMinutes(1), "the strict tenant's device list");
        var list = loading.GetAwaiter().GetResult();
        if (list.FilesAvailable)
        {
            throw new InvalidOperationException(
                "The strict capture tenant offers the files door, so the refusal figure would show no refusal. "
                + "A strict tenant must refuse plaintext doors (ADR 0829) — check the capture tenant's mode.");
        }

        return new DeviceEditDialog(null, list.EncryptMailLocked, _ => Task.CompletedTask,
            filesLocked: !list.FilesAvailable);
    }

    /// <summary>
    /// Renders one of the sealed document's two dialogs from the LIVE app (#2314): the audience it is encrypted for,
    /// or what its content is sealed to. Both read through the details pane's own loaders, so the figure shows what the
    /// product would show a user who opened the dialog.
    /// </summary>
    private static void CaptureSealedDialog(MainWindowViewModel viewModel, string screen, string path)
    {
        if (screen == "sealed-audience")
        {
            var loading = viewModel.LoadDetailAudienceAsync();
            PumpUntil(loading, TimeSpan.FromMinutes(1), "the sealed document's audience");
            var audience = loading.GetAwaiter().GetResult()
                ?? throw new InvalidOperationException(
                    $"'{MainWindowViewModel.LiveShotSealedDocument}' advertises no audience, so the figure would be an "
                    + "empty dialog. The fixture seals the document and declares its audience (SealedAudienceFixture).");
            CaptureDialog(new ContentAudienceDialog(audience, viewModel.DetailDocumentName), path);
            return;
        }

        var inspecting = viewModel.LoadDetailSealInspectionAsync();
        PumpUntil(inspecting, TimeSpan.FromMinutes(1), "the sealed document's seal inspection");
        var inspection = inspecting.GetAwaiter().GetResult()
            ?? throw new InvalidOperationException(
                $"'{MainWindowViewModel.LiveShotSealedDocument}' advertises no seal inspection, so the figure would be an "
                + "empty dialog. The document wears the Sealed mask and holds an envelope (SealedAudienceFixture).");
        var name = viewModel.DetailDocumentName;
        var dialog = new SealInspectionDialog(
            inspection, string.Format(CultureInfo.CurrentCulture, Strings.Get("SealTitle"), name), name);
        dialog.Show();
        Dispatcher.UIThread.RunJobs();
        dialog.UpdateLayout();

        // Open the first recipient, as the fixture-path hook does: the details level is part of what the figure
        // documents, and it is the only place the key's reference and the CMS method are visible.
        if (dialog.GetVisualDescendants().OfType<Expander>().FirstOrDefault() is { } first)
        {
            first.IsExpanded = true;
            // The expander opens through a transition: advance the render timer far enough for the animation to
            // settle, or the chevron glyphs are captured mid-flight and two runs differ by a few antialiased pixels.
            for (var i = 0; i < 10; i++)
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(60);
                Dispatcher.UIThread.RunJobs();
            }

            dialog.UpdateLayout();
        }

        CaptureDialog(dialog, path);
    }

    /// <summary>Shows a dialog window headlessly and writes its frame — a dialog has no MainWindow to be part of.</summary>
    private static void CaptureDialog(Window dialog, string path)
    {
        if (!dialog.IsVisible)
        {
            dialog.Show();
        }

        Dispatcher.UIThread.RunJobs();
        dialog.UpdateLayout();
        var frame = dialog.CaptureRenderedFrame()
            ?? throw new InvalidOperationException(
                "The headless platform produced no frame for the dialog, so no figure was written. A capture that "
                + "silently wrote nothing is how a stale PNG ships (the skipped-capture lesson).");
        frame.Save(path);
        DesktopLog.Info("live capture → {Path}", path);
    }

    /// <summary>Runs the dispatcher until <paramref name="task"/> completes, surfacing its failure.</summary>
    private static void PumpUntil(Task task, TimeSpan timeout, string what)
    {
        PumpUntil(() => task.IsCompleted, timeout, what);

        // GetAwaiter().GetResult() rather than .Wait(), so a server refusal arrives as itself rather than
        // wrapped in an AggregateException whose message names nothing.
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> done, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow > deadline)
            {
                // Loudly, with the elapsed budget named: a capture that times out silently and writes a PNG of
                // whatever had arrived is how a manual comes to show a half-loaded screen.
                throw new TimeoutException(
                    $"Live capture gave up after {timeout.TotalSeconds:N0}s waiting for {what}. The app is "
                    + "reachable (the token was accepted) or this would have failed differently — so something "
                    + "the figure needs never arrived.");
            }

            Thread.Sleep(25);
        }

        Dispatcher.UIThread.RunJobs();
    }

    internal static void Render(string path, bool demo, string? pdfPath = null, string? quickLookPath = null)
    {
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .WithBrandFont()
            .SetupWithoutStarting();

        if (Environment.GetCommandLineArgs().Contains("--dark") && Application.Current is { } app)
        {
            app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        }

        var viewModel = new MainWindowViewModel();
        // `--envbanner <id>` renders the environment strip (#501) — the only way to see it headlessly, since
        // it otherwise exists only after a real login chose a real profile.
        var envIndex = Array.IndexOf(Environment.GetCommandLineArgs(), "--envbanner");
        if (envIndex >= 0)
        {
            viewModel.EnvBanner.Set(Environment.GetCommandLineArgs()[envIndex + 1]);
        }

        if (demo)
        {
            if (Environment.GetCommandLineArgs().Contains("--search"))
            {
                viewModel.PopulateSearchDemoForScreenshot();
            }
            else if (Environment.GetCommandLineArgs().Contains("--intray"))
            {
                viewModel.PopulateIntrayDemoForScreenshot();
            }
            else if (Environment.GetCommandLineArgs().Contains("--hitoverlay"))
            {
                PopulateHitOverlay(viewModel);
            }
            else if (Environment.GetCommandLineArgs().Contains("--maskedit"))
            {
                viewModel.PopulateMaskEditForScreenshot();
            }
            else if (Environment.GetCommandLineArgs().Contains("--workflow"))
            {
                viewModel.PopulateWorkflowDemoForScreenshot();
                if (Environment.GetCommandLineArgs().Contains("--tasks"))
                {
                    viewModel.SelectedTab = 5; // Tasks tab
                }
            }
            else if (Environment.GetCommandLineArgs().Contains("--users"))
            {
                viewModel.PopulateUsersGroupsDemoForScreenshot();
                viewModel.SelectedTab = 6; // Users & groups tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--audit"))
            {
                viewModel.PopulateAuditDemoForScreenshot();
                viewModel.SelectedTab = 7; // Audit tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--recyclebin"))
            {
                viewModel.IsLoggedIn = true;
                viewModel.RecycleBin.PopulateDemoForScreenshot();
                viewModel.SelectedTab = 4; // Recycle bin tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--legalholds"))
            {
                viewModel.PopulateLegalHoldsDemoForScreenshot();
                viewModel.SelectedTab = 8; // Legal holds tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--retention"))
            {
                viewModel.PopulateRetentionDemoForScreenshot();
                viewModel.SelectedTab = 9; // Retention tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--tagstab"))
            {
                viewModel.PopulateTagsDemoForScreenshot();
                viewModel.SelectedTab = 12; // Tag catalog tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--tenant"))
            {
                viewModel.PopulateTenantSettingsDemoForScreenshot();
                viewModel.SelectedTab = 10; // Tenant tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--contacts"))
            {
                viewModel.IsLoggedIn = true;
                viewModel.ContactsTab.PopulateDemoForScreenshot();
                viewModel.SelectedTab = 13; // Contacts tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--calendar"))
            {
                viewModel.IsLoggedIn = true;
                viewModel.CalendarTab.PopulateDemoForScreenshot();
                viewModel.SelectedTab = 14; // Calendar tab
            }
            else if (Environment.GetCommandLineArgs().Contains("--messages"))
            {
                viewModel.IsLoggedIn = true;
                // --members: a group's members in the right pane; --people: the picker making a new group; --file: a sent text
                // opened in the app from memory (ADR 0967).
                var args = Environment.GetCommandLineArgs();
                viewModel.MessagesTab.PopulateDemoForScreenshot(
                    args.Contains("--members") ? MessagesPane.Members : args.Contains("--people") ? MessagesPane.People
                    : args.Contains("--file") ? MessagesPane.File : MessagesPane.Thread);
                viewModel.SelectedTab = MainWindowViewModel.MessagesTabIndex;
            }
            else if (Environment.GetCommandLineArgs().Contains("--passwords"))
            {
                // --edit: the edit form with the generator open; otherwise an opened entry in the preview (ADR 0968).
                viewModel.IsLoggedIn = true;
                viewModel.PasswordsTab.PopulateDemoForScreenshot(Environment.GetCommandLineArgs().Contains("--edit") ? PasswordsDemo.Edit : PasswordsDemo.Entry);
                viewModel.SelectedTab = MainWindowViewModel.PasswordsTabIndex;
            }
            else if (Environment.GetCommandLineArgs().Contains("--checkout"))
            {
                viewModel.IsLoggedIn = true;
                viewModel.Checkout.PopulateDemoForScreenshot();
                viewModel.SelectedTab = 2; // Check-out tab
            }
            else
            {
                viewModel.PopulateDemoForScreenshot();
            }
        }

        if (pdfPath is not null)
        {
            viewModel.SetPreviewPagesForScreenshot(Services.PreviewRenderer.RenderPdfPages(File.ReadAllBytes(pdfPath)));
            if (demo)
            {
                // Match the seeded web annotations on the invoice (ADR 0502): a yellow sticky note over the first
                // line item + an amber highlight over the total row (Kind 0 = note, 1 = highlight; normalized coords).
                viewModel.SetPreviewNotesForScreenshot(
                [
                    new NoteBox(Guid.NewGuid(), 0, 0.085, 0.30, 0.30, 0.085, "#FFF59D", CanEdit: true, "Pos. 1: Preis gemäss Rahmenvertrag geprüft ✓"),
                    new NoteBox(Guid.NewGuid(), 1, 0.575, 0.49, 0.345, 0.03, "#FFD54A", CanEdit: true),
                ]);
            }
        }

        // `--quicklook <file>`: the office-preview fixture twin (ADR 1269 §3). The shared library builds the page
        // model, the desktop renderer draws it, and the attribution badge names quick look — the same state the
        // live `office-preview` screen shows where no office suite is installed and the server has no rendition.
        if (quickLookPath is not null)
        {
            var document = Alcifra.OfficePreview.QuickLookEngine.Render(File.ReadAllBytes(quickLookPath), Path.GetExtension(quickLookPath))
                ?? throw new InvalidOperationException($"Quick look could not render '{quickLookPath}' for the screenshot.");
            viewModel.SetPreviewPagesForScreenshot(Services.QuickLookRenderer.RenderPages(document));
            viewModel.Preview.PreviewConverted = true;
            viewModel.Preview.PreviewSource = Alcifra.Presentation.OfficePreviewSource.QuickLook;
        }

        // `--enveloped` again AFTER the pdf pages: SetPreviewPagesForScreenshot resets the preview state, so the
        // badge the demo populator set would otherwise be cleared on every PDF figure (#2590).
        if (Environment.GetCommandLineArgs().Contains("--enveloped"))
        {
            viewModel.Preview.ContentWasEnveloped = true;
        }

        // Maximize the preview before first render so the full-screen overlay is arranged from the start.
        if (Environment.GetCommandLineArgs().Contains("--fullscreen"))
        {
            viewModel.Preview.PreviewFullscreen = true;
        }

        // `--narrow`: hand the preview's neighbours most of the width, so the preview column is about as narrow
        // as a user can drag it to. Issue #480's second half is only visible here — the default layout is wide
        // enough to hide a toolbar that does not wrap.
        if (Environment.GetCommandLineArgs().Contains("--narrow"))
        {
            viewModel.TreeWidth = new Avalonia.Controls.GridLength(4, Avalonia.Controls.GridUnitType.Star);
            viewModel.ListWidth = new Avalonia.Controls.GridLength(9, Avalonia.Controls.GridUnitType.Star);
            viewModel.ChatWidth = new Avalonia.Controls.GridLength(6, Avalonia.Controls.GridUnitType.Star);
        }

        var window = new MainWindow { DataContext = viewModel };

        // `--tall`: double the window height, for panes whose newest content lives below the default fold
        // (the Tenant tab's Modules section was the first) — a scrolling pane's bottom is otherwise
        // invisible to every capture, and an unlooked-at render is where defects live (the --menu lesson).
        if (Environment.GetCommandLineArgs().Contains("--tall"))
        {
            window.Height = 2100;
        }

        window.Show();
        Dispatcher.UIThread.RunJobs();

        // `--fit-page`: the zoom that fits the whole page (#480), applied AFTER the first arrange because it is
        // measured from the pane the preview actually got.
        if (Environment.GetCommandLineArgs().Contains("--fit-page"))
        {
            viewModel.Preview.FitPageCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
        }

        // `--marked`: put the selected-node ring on a real tree node so it can be looked at (#696). The ring is
        // the kind of thing that is perfectly true in the view-model and absent on screen, which no assertion
        // about IsMarked can catch.
        //
        // It marks a NAMED node rather than "the first child": the first attempt marked the demo tree's "…"
        // placeholder and rendered nothing, which read as a broken style and was not one. Two things had
        // changed between that render and the working one — the brush AND the target — and only re-running with
        // the original brush showed which mattered. It was the target.
        if (Environment.GetCommandLineArgs().Contains("--marked"))
        {
            var target = viewModel.Tree.FirstOrDefault(n => n.Name == "Demo Repository") ?? viewModel.Tree.First();
            target.IsMarked = true;
            Dispatcher.UIThread.RunJobs();
        }

        // `--menu`: open the tree context menu with its "New" submenu expanded, so the one part of this client
        // nobody could see gets into a screenshot.
        //
        // It turns out Avalonia's headless platform hosts a ContextMenu as an OVERLAY inside the window rather
        // than as a separate top-level, so CaptureRenderedFrame includes it — I had previously asserted the
        // opposite and left the desktop menu unlooked-at through three changes on the strength of that guess.
        // The first thing this flag rendered was a real defect: the submenu's entries were the only items in
        // that menu with no icon, because the ItemContainerTheme bound Header and Command and nothing else.
        //
        // The admits list is SYNTHETIC — demo data carries no masks, so the entries stand in for what a server
        // sends. That makes this a check on how the menu RENDERS (icons, alignment, nesting), not on which
        // entries a folder offers; the latter is CreatableChildrenTests and DesktopAdmitsMenuTests.
        if (Environment.GetCommandLineArgs().Contains("--menu"))
        {
            viewModel.TreeContextAdmits =
            [
                ViewModels.TreeMenuEntry.Create("Folder", "mdi-folder", () => { }),
                ViewModels.TreeMenuEntry.Create("Addressbook", "mdi-book-account", () => { }),
                ViewModels.TreeMenuEntry.Create("Calendar", "mdi-calendar", () => { }),
                // The two item kinds (#689). No real folder offers all five at once — an Addressbook offers
                // only Contact — but this list exists to check how an entry RENDERS, and an item's glyph
                // beside a folder's is the comparison worth being able to see.
                ViewModels.TreeMenuEntry.Create("Contact", "mdi-card-account-details", () => { }),
                ViewModels.TreeMenuEntry.Create("Appointment", "mdi-calendar-clock", () => { }),
            ];
            viewModel.TreeContextCanCreateAny = true;
            Dispatcher.UIThread.RunJobs();

            if (window.GetVisualDescendants().OfType<Avalonia.Controls.TreeView>().FirstOrDefault()?.ContextMenu is { } menu)
            {
                menu.Open();
                Dispatcher.UIThread.RunJobs();

                // The submenu has to be opened EXPLICITLY: it expands on hover, and a headless run has no
                // pointer, so without this the capture shows a collapsed "New ▸" and proves nothing.
                foreach (var item in menu.GetLogicalDescendants().OfType<Avalonia.Controls.MenuItem>().Where(m => m.ItemCount > 0))
                {
                    item.Open();
                }

                Dispatcher.UIThread.RunJobs();
            }
        }

        // Force a hovered word so the light-grey hover box (ADR "Copy a preview word to the clipboard") shows in
        // the otherwise-static screenshot.
        if (Environment.GetCommandLineArgs().Contains("--hitoverlay"))
        {
            var overlay = window.GetVisualDescendants().OfType<Views.HighlightOverlay>().FirstOrDefault();
            if (overlay?.Words is { } words && words.FirstOrDefault(w => w.Text == "Xylophonkatze") is { } word)
            {
                overlay.SetHoveredForScreenshot(word);
                Dispatcher.UIThread.RunJobs();
            }
        }

        // Collapse AFTER the first arrange (as an interactive click would), then re-arrange — this reproduces
        // the collapse re-layout path (which previously NRE'd when the GridSplitter was nested in a gutter Grid).
        if (Environment.GetCommandLineArgs().Contains("--collapsed"))
        {
            viewModel.ToggleTreeCommand.Execute(null);
            viewModel.ToggleChatCommand.Execute(null);
            viewModel.ToggleIndexCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
        }

        // `--module-action`: put a module's pick-then-act button in the detail pane (core ADR 0786), as
        // SYNTHETIC state — demo data has no active module.
        //
        // HONEST WARNING, so nobody re-discovers this the hard way: the detail pane's height comes from the
        // workbench splitter, and this button sits BELOW that fold, so the capture does not show it —
        // neither this one nor the LABELED generic actions beside it, which was verified by injecting one of
        // those as a control and seeing it equally absent. The flag still sets real view-model state, and
        // the surface itself is covered by a view-model test rather than by a picture.
        if (Environment.GetCommandLineArgs().Contains("--module-action"))
        {
            viewModel.SetDetailModuleActions(
            [
                new Alcifra.ApiClient.DocumentsClient.ModuleActionInfo(
                    // Obviously-fake hrefs: nothing fetches them, and a realistic-looking api/ path here
                    // would read as this client composing one (ADR 0543's guard counts the shape, rightly).
                    "flight-school:hand-over", "Hand over to…",
                    "(demo)/substitutes",
                    "(demo)/commit",
                    "email", "Who takes this flight over?"),
            ]);
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
        }

        // `--workflow-steps`: a review in progress on the selected document (#691), as synthetic state — the
        // transitions the server would advertise to its reviewer, so the ribbon's and the menu's Workflow step
        // entries can be looked at (ADR 0970). With `--ribbon-workflow` the ribbon's menu is opened.
        if (Environment.GetCommandLineArgs().Contains("--workflow-steps"))
        {
            viewModel.SetWorkflowTransitionsForScreenshot(["approve", "reject", "reassign"]);
            Dispatcher.UIThread.RunJobs();
            if (Environment.GetCommandLineArgs().Contains("--ribbon-workflow")
                && window.GetVisualDescendants().OfType<Avalonia.Controls.Button>()
                    .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "ribbon-workflow-steps") is { Flyout: { } steps } stepsButton)
            {
                steps.ShowAt(stepsButton);
                Dispatcher.UIThread.RunJobs();
            }
        }

        // `--doc-menu`: open the contents list's context menu on the selected document with its Actions submenu
        // expanded (ADR 0970), so the actions that left the details pane can be looked at where they now live.
        // Combine with `--module-action` for a server-supplied entry; `--workflow-steps` adds a review in progress.
        if (Environment.GetCommandLineArgs().Contains("--doc-menu"))
        {
            if (window.GetVisualDescendants().OfType<Avalonia.Controls.ListBox>().FirstOrDefault(l => l.Name == "ContentsList")?.ContextMenu is { } menu)
            {
                menu.Open();
                Dispatcher.UIThread.RunJobs();
                // Opened by its automation id: the generic "has items" walk the tree menu uses found nothing here,
                // because this submenu's items arrive through a binding after the menu is realised.
                if (menu.GetLogicalDescendants().OfType<Avalonia.Controls.MenuItem>()
                        .FirstOrDefault(m => Avalonia.Automation.AutomationProperties.GetAutomationId(m) == "ctx-document-actions") is { } actions)
                {
                    actions.IsSubMenuOpen = true;
                }

                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
        }

        // `--ribbon-actions`: open the ribbon's Actions menu (ADR 0970) — with `--module-action`, the
        // server-supplied entries as the Documents group offers them.
        if (Environment.GetCommandLineArgs().Contains("--ribbon-actions"))
        {
            if (window.GetVisualDescendants().OfType<Avalonia.Controls.Button>()
                    .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "ribbon-document-actions") is { Flyout: { } flyout } button)
            {
                flyout.ShowAt(button);
                Dispatcher.UIThread.RunJobs();
            }
        }

        var frame = window.CaptureRenderedFrame();
        frame?.Save(path);
    }

    // Seeds the workbench with the sample scanned invoice + its real OCR word boxes and a find query, to show
    // the search hit-overlay (ADR "Search hit overlay") in a headless screenshot.
    private static void PopulateHitOverlay(MainWindowViewModel viewModel)
    {
        viewModel.PopulateDemoForScreenshot();

        var samplePath = Path.Combine(AppContext.BaseDirectory, "Assets", "hitoverlay-sample.png");
        if (!File.Exists(samplePath))
        {
            return;
        }

        using var stream = File.OpenRead(samplePath);
        var image = new Avalonia.Media.Imaging.Bitmap(stream);

        // Real boxes measured from the sample invoice's OCR layout (normalized 0..1).
        var words = new List<Alcifra.ApiClient.VersionsClient.TextLayoutBox>
        {
            new("Alpsteinwerk", 0.0871, 0.0490, 0.2315, 0.0251),
            new("RECHNUNG", 0.0831, 0.2668, 0.2395, 0.0257),
            new("Rechnungsnummer:", 0.0798, 0.3107, 0.2024, 0.0165),
            new("Rechnungsdatum:", 0.0790, 0.3347, 0.1831, 0.0165),
            new("Kennwort:", 0.0774, 0.3803, 0.1000, 0.0205),
            new("Xylophonkatze", 0.2379, 0.3854, 0.1492, 0.0160),
            new("Total:", 0.6581, 0.5981, 0.0589, 0.0205),
        };

        viewModel.PopulateHitOverlayForScreenshot(image, words, "Rechnung");
    }
}
