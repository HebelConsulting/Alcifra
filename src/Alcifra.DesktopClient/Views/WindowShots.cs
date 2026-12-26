using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.DesktopClient.Views;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// The standalone-window screenshot hooks (issue #466): each renders ONE dialog or window headlessly to PNG —
/// surfaces no full-app screenshot can show, checked without a display.
/// </summary>
/// <remarks>
/// Moved verbatim out of <c>Program.cs</c>, which is on the 1000-line standing-debt list and is a switchboard:
/// it dispatches, and these bodies were a quarter of it. Same recipe as <see cref="SearchFieldCheck"/> and
/// <see cref="OpenShortcutCheck"/>, batched because the nine hooks are one kind of thing.
/// </remarks>
public static class WindowShots
{
    /// <summary>
    /// The card PIN prompt over the invented card, named as a multi-card prompt names it (#1500, #2590) — the
    /// <c>--card-screenshot --pin --rows</c> figure's window, and the strict film's PIN scene (ADR 1099). The caller
    /// has already set the headless platform up.
    /// </summary>
    internal static Avalonia.Controls.Window OfficeCardPinDialog() =>
        new Views.CardPinDialog(new Alcifra.HardwareKeys.CardBeingUnlocked(
            "YubiKey 5C NFC", "67 240 118", "Office key"));

    /// <summary>Runs the matching hook, if any; false means the argument belonged to somebody else.</summary>
    public static bool TryRun(string[] args)
    {
        // Test the hardware key (ADR 0955) — its own file, the hook carries a sample report.
        if (KeyTestShot.TryRun(args))
        {
            return true;
        }

        // Inspect seal (#2291) — its own file, the hook carries a sample report.
        if (SealInspectionShot.TryRun(args))
        {
            return true;
        }

        // Headless render of the annotation dialog in SHAPE (markup) mode — verifies the palette is offered with
        // an optional label so a highlight can be recoloured (ADR "Annotation shape recolour"):
        // `--annotationshape-screenshot <out.png>`.
        var annShapeShotIndex = Array.IndexOf(args, "--annotationshape-screenshot");
        if (annShapeShotIndex >= 0 && annShapeShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var shapeDialog = new AnnotationDialog("", "#8BC34A", "Demo Admin", canEdit: true, canDelete: true, isShape: true);
            shapeDialog.Show();
            Dispatcher.UIThread.RunJobs();
            shapeDialog.CaptureRenderedFrame()?.Save(args[annShapeShotIndex + 1]);
            return true;
        }

        // Headless render of the sort & rotate dialog over a REAL multi-page PDF (#522, manual figure #527):
        // `--sortdialog-screenshot <out.png> <pdf>`. The sample's mis-rotated page 4 is turned a quarter
        // right first, so the figure shows the feature rather than a grid of upright tiles — and rendering
        // through PreviewRenderer means the same PDFium path the product uses is what produced the pictures.
        var sortShotIndex = Array.IndexOf(args, "--sortdialog-screenshot");
        if (sortShotIndex >= 0 && sortShotIndex + 2 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var pages = Services.PreviewRenderer.RenderPdfPages(File.ReadAllBytes(args[sortShotIndex + 2]));
            var sortDialog = new SortPagesDialog(Path.GetFileName(args[sortShotIndex + 2]), pages.Cast<Avalonia.Media.Imaging.Bitmap?>().ToList());
            // The sample batch's page 4 is the deliberately mis-rotated one — show it mid-fix, a quarter
            // turn from upright, so the figure carries both the problem and the remedy.
            if (sortDialog.Pages.Count > 3)
            {
                sortDialog.Pages[3].RotateRight();
            }

            sortDialog.Show();
            Dispatcher.UIThread.RunJobs();
            sortDialog.CaptureRenderedFrame()?.Save(args[sortShotIndex + 1]);
            return true;
        }

        // Headless render of the mail-domains dialog (#667, ADR 0692): `--maildomains-screenshot <out.png>`.
        // Synthetic rows, because a screenshot run reaches no server — so this checks how the dialog RENDERS,
        // not what the API returns. Both states are present deliberately: an unverified domain with its
        // challenge, which is the case an administrator has to act on, and a verified one with no verify
        // button, which is the rel-driven affordance the whole surface turns on.
        var mailDomainsShotIndex = Array.IndexOf(args, "--maildomains-screenshot");
        if (mailDomainsShotIndex >= 0 && mailDomainsShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            var domains = ViewModels.MailDomainsViewModel.ForScreenshot();
            var mailDialog = new MailDomainsDialog(domains);
            mailDialog.Show();
            Dispatcher.UIThread.RunJobs();
            mailDialog.CaptureRenderedFrame()?.Save(args[mailDomainsShotIndex + 1]);
            return true;
        }

        // Headless render of the move/reference drop dialog — catches XAML/icon load crashes:
        // `--dropdialog-screenshot <out.png>`.
        var dropShotIndex = Array.IndexOf(args, "--dropdialog-screenshot");
        if (dropShotIndex >= 0 && dropShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var dropDialog = new DropActionDialog("Move 'Quarterly Report.pdf' here, or place a reference (shortcut) that leaves it where it is?");
            dropDialog.Show();
            Dispatcher.UIThread.RunJobs();
            dropDialog.CaptureRenderedFrame()?.Save(args[dropShotIndex + 1]);
            return true;
        }

        // Headless render of the audience editor (ADR 0983): `--audience-screenshot <out.png>`. A Window reached from
        // "Encrypted for…" and New sealed document, so nothing else can load it headless. `--rows` fills it with a
        // manager, a member, a group, one member no longer in effect and two readers to add, so the POPULATED layout is
        // checked.
        var audienceShotIndex = Array.IndexOf(args, "--audience-screenshot");
        if (audienceShotIndex >= 0 && audienceShotIndex + 1 < args.Length)
        {
            var audienceLangIndex = Array.IndexOf(args, "--lang");
            if (audienceLangIndex >= 0 && audienceLangIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[audienceLangIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            var audience = new Views.ContentAudienceDialog();
            if (args.Contains("--rows"))
            {
                audience.FillForShot();
            }

            audience.Show();
            Dispatcher.UIThread.RunJobs();
            audience.CaptureRenderedFrame()?.Save(args[audienceShotIndex + 1]);
            return true;
        }

        // Headless render of the Devices window (#2394): `--devices-screenshot <out.png> [--rows]`. A Window reached
        // from the WebDAV ribbon button and the title-bar menu, so nothing else can load it headless. `--rows` fills it
        // with a device that reaches files, one that does not (its Connect WebDAV disabled with the reason), an earlier
        // password, every server address and an OPEN Connect panel — the new column and the panel in one frame.
        var devicesShotIndex = Array.IndexOf(args, "--devices-screenshot");
        if (devicesShotIndex >= 0 && devicesShotIndex + 1 < args.Length)
        {
            var devicesLangIndex = Array.IndexOf(args, "--lang");
            if (devicesLangIndex >= 0 && devicesLangIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[devicesLangIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            var devices = new Views.DevicesDialog();
            if (args.Contains("--rows"))
            {
                devices.FillForShot();
            }

            devices.Show();
            Dispatcher.UIThread.RunJobs();
            devices.CaptureRenderedFrame()?.Save(args[devicesShotIndex + 1]);
            return true;
        }

        // Headless render of the device dialog with the files switch locked (#2590, ADR 0829, #2311): the tenant
        // refuses plaintext doors, so the switch is shown locked with the reason. `--device-screenshot <out.png>
        // [--files-locked]`. The live strict capture overwrites this with the server's own answer (Screens.cs).
        var deviceShotIndex = Array.IndexOf(args, "--device-screenshot");
        if (deviceShotIndex >= 0 && deviceShotIndex + 1 < args.Length)
        {
            var deviceLangIndex = Array.IndexOf(args, "--lang");
            if (deviceLangIndex >= 0 && deviceLangIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[deviceLangIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            var deviceDialog = new Views.DeviceEditDialog(null, encryptLocked: false, _ => Task.CompletedTask,
                filesLocked: args.Contains("--files-locked"));
            deviceDialog.Show();
            Dispatcher.UIThread.RunJobs();
            deviceDialog.UpdateLayout();
            deviceDialog.CaptureRenderedFrame()?.Save(args[deviceShotIndex + 1]);
            return true;
        }

        // Headless render of "Enrol a certificate" again (#1398, ADR 0831; inline token list #2843):
        // `--card-screenshot <out.png>`. `--rows` injects synthetic token rows so the populated layout — a checked
        // enrolled certificate, a selectable one with an amber concern line — can be checked without a card;
        // without it the real reader runs and the figure shows whatever this machine actually has, which is how the
        // empty and "no module" states get looked at.
        var cardShotIndex = Array.IndexOf(args, "--card-screenshot");
        if (cardShotIndex >= 0 && cardShotIndex + 1 < args.Length)
        {
            var cardLangIndex = Array.IndexOf(args, "--lang");
            if (cardLangIndex >= 0 && cardLangIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[cardLangIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            // `--pin` renders the PIN prompt instead (#1353, ADR 0832). Same reason as everything else here:
            // it is a Window, so nothing else can look at it — and it appears only when a user with a card
            // opens an encrypted document, which is the worst possible moment to discover a XAML load crash.
            // Otherwise the self-enrolment dialog (ABI 1.3, ADR 0864) renders: `--rows` / `--enrol` with
            // synthetic token rows, the default with the real token reader and no server.
            Avalonia.Controls.Window cardWin;
            if (args.Contains("--pin"))
            {
                // --rows names the card and its certificate, as a multi-card prompt does (#1500); the values are
                // INVENTED (ADR 1099) and match the strict capture figures' reader key (#2590).
                cardWin = args.Contains("--rows") ? OfficeCardPinDialog() : new Views.CardPinDialog();
            }
            else
            {
                var enrol = new Views.SelfEnrolmentDialog();
                if (args.Contains("--rows") || args.Contains("--enrol"))
                {
                    enrol.FillForShot();
                }
                else
                {
                    enrol.FillForShotFromHardware();
                }

                cardWin = enrol;
            }

            cardWin.Show();
            Dispatcher.UIThread.RunJobs();
            cardWin.CaptureRenderedFrame()?.Save(args[cardShotIndex + 1]);
            return true;
        }

        // Headless render of the PKCS#11 module list (#2818): `--modules-screenshot <out.png> [--rows] [--edit]`. A
        // Window reached from "Enrol a certificate" → "Modules…", so nothing else loads it headless; `--rows` shows
        // two configured modules rather than whatever this machine has saved, and `--edit` opens the edit panel
        // (name, library path field and file picker).
        var modulesShotIndex = Array.IndexOf(args, "--modules-screenshot");
        if (modulesShotIndex >= 0 && modulesShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var modulesDialog = new Views.Pkcs11ModulesDialog();
            if (args.Contains("--rows"))
            {
                modulesDialog.FillForShot();
            }

            if (args.Contains("--edit"))
            {
                modulesDialog.ShowEditForShot();
            }

            modulesDialog.Show();
            Dispatcher.UIThread.RunJobs();
            modulesDialog.CaptureRenderedFrame()?.Save(args[modulesShotIndex + 1]);
            return true;
        }

        // Headless render of a live module report (#2826, ABI 2.7, ADR 1175): `--report-screenshot <out.png>` — the
        // dynamic table, filters, sum rows and downloads built from sample data, without a module or a server.
        var reportShotIndex = Array.IndexOf(args, "--report-screenshot");
        if (reportShotIndex >= 0 && reportShotIndex + 1 < args.Length)
        {
            var reportLangIndex = Array.IndexOf(args, "--lang");
            if (reportLangIndex >= 0 && reportLangIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[reportLangIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var report = new ViewModels.ModuleReportViewModel(
                "report",
                (_, _) => Task.FromResult<Alcifra.ApiClient.ModuleReportInfo?>(new Alcifra.ApiClient.ModuleReportInfo(
                    [
                        new("kind", "Own/Foreign", "text", false),
                        new("document", "Document", "text", true) { IsSortable = true },
                        new("number", "Invoice number", "text", false) { IsSortable = true },
                        new("date", "Issue date", "date", false) { IsSortable = true },
                        new("net", "Net total", "decimal", false),
                        new("gross", "Gross total", "decimal", false) { IsSortable = true },
                    ],
                    [
                        new(new string?[] { "Own", "Invoice 2026-001", "RE-2026-001", "2026-12-01", "1000.00", "1190.00" }, Guid.NewGuid(), null, true),
                        new(new string?[] { "Foreign", "Invoice 2026-002", "RE-2026-002", "2026-12-02", "500.00", "595.00" }, Guid.NewGuid(), null, false),
                    ],
                    [
                        new(new string?[] { "Sum (EUR, 2 invoices)", "", "", "", "1500.00", "1785.00" }, null, null, false),
                    ],
                    [new("Without date", [new(new string?[] { "Own", "Undated invoice", "RE-2026-003", "", "10.00", "11.90" }, null, null, false)])],
                    [new("year", "Year", [new("2026", "2026"), new("2025", "2025")], "2026"), new("period", "Period", [new("year", "Entire year"), new("q4", "Q4")], "year")],
                    [new("german", "German CSV", "#"), new("iso", "ISO CSV", "#")])
                {
                    TotalRows = 240,
                    Page = 1,
                    PageSize = 100,
                    SortKey = "date",
                    SortDescending = true,
                    SearchLabel = "Search invoices",
                    Search = string.Empty,
                }),
                _ => Task.FromResult<Alcifra.ApiClient.ModuleReportDownload?>(null),
                (_, _) => Task.CompletedTask);
            report.LoadAsync().GetAwaiter().GetResult();
            var reportWindow = new Avalonia.Controls.Window
            {
                Width = 1000,
                Height = 520,
                Title = "Module report",
                Content = new Views.ModuleReportView { DataContext = report },
            };
            reportWindow.Show();
            Dispatcher.UIThread.RunJobs();
            reportWindow.CaptureRenderedFrame()?.Save(args[reportShotIndex + 1]);
            return true;
        }

        // Headless render of the notification preferences dialog with the client-diagnostics block (#2684 slice C):
        // `--notification-preferences-screenshot <out.png> [--forced]`. The block only shows for a signed-in session
        // with a live policy, which a headless render cannot have — so the prepared notice renders the same code path.
        var notifShotIndex = Array.IndexOf(args, "--notification-preferences-screenshot");
        if (notifShotIndex >= 0 && notifShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var dialog = new Views.NotificationPreferencesDialog(null!)
            {
                // SizeToContent never settles inside a headless frame; an explicit height captures the whole dialog.
                SizeToContent = Avalonia.Controls.SizeToContent.Manual,
                Height = 420,
            };
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            dialog.RenderDiagnostics(args.Contains("--forced")
                ? new Alcifra.ApiClient.ClientDiagnostics.ClientDiagnosticsNotice(true, "Warning", SilenceOffered: false, Silenced: false, Forced: true)
                : new Alcifra.ApiClient.ClientDiagnostics.ClientDiagnosticsNotice(true, "Information", SilenceOffered: true, Silenced: false, Forced: false));
            // The block changes the window's SizeToContent height: let the layout settle at render priority, or the
            // capture is the pre-resize frame.
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Render);
            Dispatcher.UIThread.RunJobs();
            dialog.CaptureRenderedFrame()?.Save(args[notifShotIndex + 1]);
            return true;
        }

        // Headless render of the server manager (ADR "Desktop server configuration") — catches XAML/binding load
        // crashes: `--servers-screenshot <out.png>`.
        var serversShotIndex = Array.IndexOf(args, "--servers-screenshot");
        if (serversShotIndex >= 0 && serversShotIndex + 1 < args.Length)
        {
            // As for `--logon-screenshot`: an optional `--lang <code>` renders this window in that language. It is
            // shown before the main window builds, so its strings are only ever seen in the language chosen at the
            // logon window — which makes a headless per-language render the only cheap way to check them (#417).
            var serversLangIndex = Array.IndexOf(args, "--lang");
            if (serversLangIndex >= 0 && serversLangIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[serversLangIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            if (args.Contains("--dark"))
            {
                Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            }

            Services.ServerPalette.PinUnlessPinned();
            var green = args.Contains("--green");
            var editShot = args.Contains("--edit");
            // A throwaway config: the default shot shows the shipped first-run server (Demo); `--green` adds its own
            // sample. Never read or write the developer's servers.json from a manual capture.
            var shotConfig = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"servers-shot-{Guid.NewGuid():N}.json");
            Services.ServerProfileStore.PathOverride = shotConfig;
            try
            {
                if (!green)
                {
                    var demo = new Services.ServerRecord
                    {
                        Name = ViewModels.LogonViewModel.DemoServerName,
                        ApiRootUrl = ViewModels.LogonViewModel.DemoServerUrl,
                    };
                    Services.ServerProfileStore.Save(new Services.ServerConfig
                    {
                        Servers = [demo],
                        Profiles =
                        [
                            new Services.ProfileRecord
                            {
                                Name = ViewModels.LogonViewModel.DemoAccount,
                                Username = ViewModels.LogonViewModel.DemoAccount,
                                ServerId = demo.Id,
                            },
                        ],
                    });
                }

                var win = new Views.ServerManagerWindow();
                ViewModels.ServerManagerViewModel? gvm = null;
                // `--green` shows the light-green "confirmed our server" tint (issue #270): on the read-only pane of a
                // merely-selected profile, or — with `--edit` — on the focused edit field. The real tint needs a
                // reachable server to probe.
                if (green)
                {
                    gvm = new ViewModels.ServerManagerViewModel();
                    gvm.Servers.Add(new Services.ServerRecord { Name = "Demo", ApiRootUrl = "https://demo.alcifra.dev" });
                    gvm.Selected = gvm.Servers[^1];
                    win.DataContext = gvm;
                    if (editShot)
                    {
                        gvm.EditCommand.Execute(null); // show the editable pane
                    }
                }

                win.Show();
                Dispatcher.UIThread.RunJobs();
                // Set the tint after the ListBox selection binding has settled (attaching the DataContext momentarily
                // resets Selected, which clears the flag), then pump another layout pass so it renders.
                if (gvm is not null)
                {
                    if (editShot)
                    {
                        gvm.EditUrlIsOurServer = true;
                        Dispatcher.UIThread.RunJobs();
                        // `--focus` also exercises the focused visual state (the "while editing" case).
                        if (args.Contains("--focus"))
                        {
                            win.GetVisualDescendants().OfType<Avalonia.Controls.TextBox>()
                                .FirstOrDefault(t => t.Name == "EditUrlBox")?.Focus();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }
                    else
                    {
                        gvm.SelectedIsOurServer = true;
                    }

                    Dispatcher.UIThread.RunJobs();
                }

                win.CaptureRenderedFrame()?.Save(args[serversShotIndex + 1]);
            }
            finally
            {
                Services.ServerProfileStore.PathOverride = null;
                try
                {
                    System.IO.File.Delete(shotConfig);
                }
                catch (System.IO.IOException)
                {
                    // Best-effort cleanup of the throwaway config.
                }
            }

            return true;
        }

        // Headless render of the startup logon window (ADR "Desktop logon window") — catches XAML/binding load
        // Render the "Edit profile" dialog headlessly (#464): `--profile-screenshot <out.png>`.
        //
        // It is a Window, so no full-app screenshot can show it, and it is the one surface where the photo
        // crop is hosted INLINE rather than as its own dialog — a layout worth a check that does not need a
        // display. Rendered without an api client: the email and current photo stay empty, which is exactly
        // the not-yet-loaded state and still proves the window builds and lays out.
        var profileShotIndex = Array.IndexOf(args, "--profile-screenshot");
        if (profileShotIndex >= 0 && profileShotIndex + 1 < args.Length)
        {
            var langIndex = Array.IndexOf(args, "--lang");
            if (langIndex >= 0 && langIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[langIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            var profileWin = new Views.EditProfileDialog();
            profileWin.Show();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
            profileWin.CaptureRenderedFrame()?.Save(args[profileShotIndex + 1]);
            return true;
        }

        // crashes: `--logon-screenshot <out.png>`.
        var logonShotIndex = Array.IndexOf(args, "--logon-screenshot");
        if (logonShotIndex >= 0 && logonShotIndex + 1 < args.Length)
        {
            // An optional `--lang <code>` renders the localized UI in that language (ADR "Desktop UI localization").
            var langIndex = Array.IndexOf(args, "--lang");
            if (langIndex >= 0 && langIndex + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[langIndex + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            if (args.Contains("--dark"))
            {
                Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            }

            Services.ServerPalette.PinUnlessPinned();
            // A throwaway config: the shot renders the shipped first-run state, never the developer's own profiles
            // (and must not write the demo-account backfill into their real servers.json).
            var shotConfig = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"logon-shot-{Guid.NewGuid():N}.json");
            Services.ServerProfileStore.PathOverride = shotConfig;
            try
            {
                var logonVm = new ViewModels.LogonViewModel();
                // `--update` injects a sample self-update result (issue #271) so the shot shows that layout, since the
                // real check needs a reachable download area (the window's Activate() runs this seam on open).
                if (args.Contains("--update"))
                {
                    logonVm.UpdateCheck = (_, _) => System.Threading.Tasks.Task.FromResult<Services.UpdateInfo?>(
                        new Services.UpdateInfo("2.0.0", $"https://{Alcifra.Theming.Brand.Shipped.Distribution.Domains.Demo}/download/clients/macos/{Alcifra.Theming.Brand.Shipped.FileStem}-2.0.0-x64.dmg", Services.ClientUpdateKind.UpdateAvailable));
                }

                var win = new Views.LogonWindow { DataContext = logonVm };
                win.Show();
                Dispatcher.UIThread.RunJobs();
                Dispatcher.UIThread.RunJobs();
                win.CaptureRenderedFrame()?.Save(args[logonShotIndex + 1]);
            }
            finally
            {
                Services.ServerProfileStore.PathOverride = null;
                try
                {
                    System.IO.File.Delete(shotConfig);
                }
                catch (System.IO.IOException)
                {
                    // Best-effort cleanup of the throwaway config.
                }
            }

            return true;
        }

        // Headless render of the two structured editors (#564, ADR 0631) — catches XAML/binding load crashes,
        // and is the only way to LOOK at a dialog on a machine with no display:
        // `--contact-screenshot <out.png>` / `--appointment-screenshot <out.png>`.
        //
        // Populated with a card and an entry shaped like a real one — several e-mails, an address, attendees,
        // reminders, a recurrence — because an empty form renders fine while the one a user actually opens can
        // clip, overlap or scroll. Optional `--lang <code>` renders it localized.
        var contactShotIndex = Array.IndexOf(args, "--contact-screenshot");
        var apptShotIndex = Array.IndexOf(args, "--appointment-screenshot");
        if ((contactShotIndex >= 0 && contactShotIndex + 1 < args.Length)
            || (apptShotIndex >= 0 && apptShotIndex + 1 < args.Length))
        {
            var langAt = Array.IndexOf(args, "--lang");
            if (langAt >= 0 && langAt + 1 < args.Length)
            {
                Alcifra.Localization.Culture.Apply(args[langAt + 1]);
            }

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            // `--create` renders the SAME dialog in New mode (#631): empty, and — with two candidate
            // collections — showing the "file it into…" picker, which no edit render ever displays. It is the
            // only way to look at the row that decides where a new item lands.
            var createShot = args.Contains("--create");

            Avalonia.Controls.Window dialog;
            string outPath;
            if (contactShotIndex >= 0 && createShot)
            {
                var blank = new ViewModels.ContactEditViewModel();
                // "headless" rather than a plausible address: this shot never follows one, and a composed
                // api/ URL here would be indistinguishable from a real violation to the guard that forbids them.
                blank.OpenForCreate(
                [
                    new ViewModels.CreateTarget("Personal / My Addressbook", "headless"),
                    new ViewModels.CreateTarget("Sales / Customers", "headless"),
                ]);
                dialog = new Views.ContactDialog(blank);
                outPath = args[contactShotIndex + 1];
            }
            else if (apptShotIndex >= 0 && createShot)
            {
                var blank = new ViewModels.AppointmentEditViewModel();
                blank.OpenForCreate(
                [
                    new ViewModels.CreateTarget("Personal / My Calendar", "headless"),
                    new ViewModels.CreateTarget("Team / Releases", "headless"),
                ]);
                dialog = new Views.AppointmentDialog(blank);
                outPath = args[apptShotIndex + 1];
            }
            else if (contactShotIndex >= 0)
            {
                var card = new ViewModels.ContactEditViewModel
                {
                    GivenName = "Anna",
                    FamilyName = "Meyer",
                    Organization = "Contoso",
                    Title = "Head of Procurement",
                    Birthday = "1990-02-15",
                    Url = "https://contoso.example",
                    Note = "Met at the trade fair.",
                    StoredFormattedName = "Anna Meyer",
                };
                card.Emails.Add(new ViewModels.ContactFieldRowViewModel { Value = "anna@example.test", Type = "work" });
                card.Emails.Add(new ViewModels.ContactFieldRowViewModel { Value = "anna.private@example.test", Type = "home" });
                card.Phones.Add(new ViewModels.ContactFieldRowViewModel { Value = "+41 79 000 00 00", Type = "mobile" });
                card.Addresses.Add(new ViewModels.ContactAddressRowViewModel
                {
                    Type = "work",
                    Street = "Bahnhofstrasse 1",
                    City = "Zurich",
                    PostalCode = "8001",
                    Country = "Switzerland",
                });
                dialog = new Views.ContactDialog(card);
                outPath = args[contactShotIndex + 1];
            }
            else
            {
                var appointment = new ViewModels.AppointmentEditViewModel
                {
                    Summary = "Weekly sync",
                    Location = "Room 3",
                    Description = "Agenda in the shared folder.",
                    StartDate = new DateTime(2026, 9, 1),
                    StartTime = new TimeSpan(14, 0, 0),
                    EndDate = new DateTime(2026, 9, 1),
                    EndTime = new TimeSpan(15, 0, 0),
                    // Two DIFFERENT zones, so the capture shows what one field could never express (ADR 0690).
                    StartTimeZoneId = "Europe/Zurich",
                    EndTimeZoneId = "America/New_York",
                    Url = "https://meet.example.test/weekly",
                    RecurrenceRule = "FREQ=WEEKLY",
                    ReminderCount = 2,
                };
                appointment.Attendees.Add(new ViewModels.AttendeeRowViewModel("Tom Fischer", "tom@example.test", "ACCEPTED"));
                appointment.Attendees.Add(new ViewModels.AttendeeRowViewModel("Eva Rossi", "eva@example.test", "NEEDS-ACTION"));
                dialog = new Views.AppointmentDialog(appointment);
                outPath = args[apptShotIndex + 1];
            }

            // Taller than the product's own dialog, so the WHOLE form including the disclosure fits in one
            // frame. Scrolling to it was tried first and does not work headlessly — the shot came back
            // identical to the unscrolled one, which is a check that silently verifies nothing.
            if (args.Contains("--raw") && dialog.DataContext is ViewModels.StructuredEditFormViewModel preForm)
            {
                dialog.Height = 1100;

                // Set BEFORE Show, through the bound property: assigning Expander.IsExpanded after the window
                // is up does not take headlessly — the shot came back with the disclosure still shut, which is
                // a check that photographs the wrong thing and calls it verified.
                preForm.RawExpanded = true;
            }

            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            // `--raw` opens the Advanced disclosure over a loaded source (#648).
            if (args.Contains("--raw") && dialog.DataContext is ViewModels.StructuredEditFormViewModel form)
            {
                form.SetRaw(
                    contactShotIndex >= 0
                        ? "BEGIN:VCARD\r\nVERSION:3.0\r\nUID:6f1c2e40-1\r\nFN:Anna Meyer\r\nORG:Contoso\r\n"
                          + "TEL;type=WORK:+41 79 000 00 00\r\nX-ABShowAs:COMPANY\r\nPHOTO;ENCODING=b:/9j/4AAQSkZJRg…\r\nEND:VCARD\r\n"
                        : "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:9a2f-77\r\nSUMMARY:Weekly sync\r\n"
                          + "DTSTART;TZID=Europe/Zurich:20260901T140000\r\nBEGIN:VALARM\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n"
                          + "END:VEVENT\r\nEND:VCALENDAR\r\n",
                    contactShotIndex >= 0 ? "vCard" : "iCalendar",
                    "\"headless\"");

                Dispatcher.UIThread.RunJobs();
            }

            dialog.CaptureRenderedFrame()?.Save(outPath);
            return true;
        }

        // Headless render of the connection-lost dialog (admin variant, details expanded) — catches XAML load
        // crashes: `--connlost-screenshot <out.png>`.
        // The reminder dialog (#1057): its time is TYPED now, and this is the only way to look at it without a
        // display. `--reminderdialog-screenshot <out.png>`.
        var reminderShotIndex = Array.IndexOf(args, "--reminderdialog-screenshot");
        if (reminderShotIndex >= 0 && reminderShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            // Deliberately NOT an api/-shaped address: nothing here is ever fetched, and a composed api URL in
            // client code is what ADR 0543's guard exists to catch — a screenshot is no reason to weaken it.
            var reminderDialog = new ReminderDialog(new ViewModels.ReminderDialogViewModel(
                new Services.AlcifraApiClient("screenshot"), "never-fetched-in-a-screenshot", "Quarterly Report.pdf"));
            reminderDialog.Show();
            Dispatcher.UIThread.RunJobs();
            reminderDialog.CaptureRenderedFrame()?.Save(args[reminderShotIndex + 1]);
            return true;
        }

        // Headless render of the Bookings… dialog over a plausible schedule — the figure the manual's
        // room-reservation section stands on: `--booking-screenshot <out.png>`.
        //
        // Rows and the form's date are FIXED values, never Today.AddDays: the manual is regenerated on main
        // and a date that moves with the calendar makes the PNG differ on every run, which reads as a content
        // change and churns the committed manual (the --intray baseline expiring at midnight taught this).
        var bookingShotIndex = Array.IndexOf(args, "--booking-screenshot");
        if (bookingShotIndex >= 0 && bookingShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();

            // Deliberately NOT an api/-shaped address (the ADR 0543 guard), and the parameterless dialog ctor
            // on purpose: the VM ctor overload wires Opened → LoadAsync, whose failed fetch would stamp an
            // exception message into the status line of the very frame being photographed.
            var bookingVm = new ViewModels.BookingDialogViewModel(
                new Services.AlcifraApiClient("screenshot"), "never-fetched-in-a-screenshot", "Meeting room Rigi")
            {
                BookingDate = new DateTime(2026, 10, 6),
                CanBook = true,
            };
            var zurich = TimeSpan.FromHours(2);
            bookingVm.Bookings.Add(new ViewModels.BookingDialogViewModel.BookingRowView(
                new Services.BookingsClient.BookingRow(Guid.NewGuid(),
                    new DateTimeOffset(2026, 10, 5, 9, 0, 0, zurich), new DateTimeOffset(2026, 10, 5, 10, 30, 0, zurich),
                    "Active", "Anna Meyer", "Quarterly review", true, "headless", "never-fetched-in-a-screenshot"),
                "05.10.2026 09:00 – 10:30", Alcifra.Localization.Strings.Get("BookStatusActive")));
            bookingVm.Bookings.Add(new ViewModels.BookingDialogViewModel.BookingRowView(
                new Services.BookingsClient.BookingRow(Guid.NewGuid(),
                    new DateTimeOffset(2026, 10, 5, 14, 0, 0, zurich), new DateTimeOffset(2026, 10, 5, 15, 0, 0, zurich),
                    "Cancelled", "Tom Fischer", "Sprint planning", false, "headless", null),
                "05.10.2026 14:00 – 15:00", Alcifra.Localization.Strings.Get("BookStatusCancelled")));

            var bookingDialog = new Views.BookingDialog { DataContext = bookingVm };
            bookingDialog.Show();
            Dispatcher.UIThread.RunJobs();
            bookingDialog.CaptureRenderedFrame()?.Save(args[bookingShotIndex + 1]);
            return true;
        }

        var connLostShotIndex = Array.IndexOf(args, "--connlost-screenshot");
        if (connLostShotIndex >= 0 && connLostShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var dialog = new Views.ConnectionLostDialog(showDetails: true,
                "System.Net.Http.HttpRequestException: Connection refused (localhost:8080)\n   at Alcifra.DesktopClient.Services.AlcifraApiClient...");
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            dialog.CaptureRenderedFrame()?.Save(args[connLostShotIndex + 1]);
            return true;
        }


        // Headless render of the OCR-language picker dialog (with sample selection) — catches XAML/binding load
        // crashes: `--ocrpicker-screenshot <out.png>`.
        var ocrPickerShotIndex = Array.IndexOf(args, "--ocrpicker-screenshot");
        if (ocrPickerShotIndex >= 0 && ocrPickerShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var catalog = new List<Services.AlcifraApiClient.OcrLanguageOption>
            {
                new("eng", "English"), new("enm", "English, Middle (1100–1500)"), new("deu", "German"),
                new("fra", "French"), new("ita", "Italian"), new("spa", "Spanish"),
                new("spa_old", "Spanish, Castilian – Old"), new("por", "Portuguese"), new("ron", "Romanian"), new("rus", "Russian"),
            };
            var picker = new OcrLanguagePickerViewModel(catalog, ["deu", "fra"]);
            var dialog = new OcrLanguagePickerDialog { DataContext = picker };
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            dialog.CaptureRenderedFrame()?.Save(args[ocrPickerShotIndex + 1]);
            return true;
        }

        // Headless render of the references dialog — catches XAML/binding load crashes:
        // `--referencesdialog-screenshot <out.png>`.
        var refShotIndex = Array.IndexOf(args, "--referencesdialog-screenshot");
        if (refShotIndex >= 0 && refShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var refsVm = new ViewModels.ReferencesViewModel(new Services.AlcifraApiClient("headless"), Guid.Empty, "Quarterly Report.pdf", "api");
            refsVm.PrimaryLocation = new ViewModels.ReferencingFolderViewModel { Id = Guid.NewGuid(), Name = "Invoices", Path = "Repositories / Contracts / Invoices" };
            refsVm.Items.Add(new ViewModels.ReferencingFolderViewModel { Id = Guid.NewGuid(), Name = "2026", Path = "Repositories / Contracts / 2026" });
            refsVm.Items.Add(new ViewModels.ReferencingFolderViewModel { Id = Guid.NewGuid(), Name = "Shared", Path = "Repositories / Team / Shared" });
            refsVm.Status = "Referenced in 2 folder(s).";
            var refsDialog = new ReferencesDialog { DataContext = refsVm };
            refsDialog.Show();
            Dispatcher.UIThread.RunJobs();
            refsDialog.CaptureRenderedFrame()?.Save(args[refShotIndex + 1]);
            return true;
        }

        // Renders the context-aware filing dialog (a document is selected on the Repositories tab, so it offers
        // file-as-version / file-in-folder / pick, ADR "Context-aware inbox filing dialog"): `--filedialog-screenshot <out.png>`.
        var fileShotIndex = Array.IndexOf(args, "--filedialog-screenshot");
        if (fileShotIndex >= 0 && fileShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var bulk = args.Contains("--bulk");
            var ctx = bulk
                ? new ViewModels.DocumentFilingContext(Guid.Empty, "", "", Guid.NewGuid(), "Invoices", "Repositories / Demo Repository / Invoices")
                : new ViewModels.DocumentFilingContext(
                    Guid.NewGuid(), "Quarterly Report.pdf", "Repositories / Demo Repository / Invoices / Quarterly Report.pdf",
                    Guid.NewGuid(), "Invoices", "Repositories / Demo Repository / Invoices");
            var pickerVm = new ViewModels.FolderPickerViewModel(new Services.AlcifraApiClient("headless"), ctx, bulk);
            pickerVm.Roots.Add(new ViewModels.TreeNodeViewModel(Guid.NewGuid(), "Demo Repository", true, _ => Task.FromResult(Enumerable.Empty<ViewModels.TreeNodeViewModel>())));
            var fileDialog = new FolderPickerDialog { DataContext = pickerVm };
            fileDialog.Show();
            Dispatcher.UIThread.RunJobs();
            fileDialog.CaptureRenderedFrame()?.Save(args[fileShotIndex + 1]);
            return true;
        }
        // The Toggle field in both positions, editable and locked (ADR 1047): `--toggle-screenshot <out.png>`.
        var toggleShotIndex = Array.IndexOf(args, "--toggle-screenshot");
        if (toggleShotIndex >= 0 && toggleShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            if (args.Contains("--dark"))
            {
                Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            }

            Avalonia.Controls.ToggleSwitch Slider(bool on, bool enabled)
            {
                var slider = new Avalonia.Controls.ToggleSwitch { IsChecked = on, IsEnabled = enabled, OnContent = "Enabled", OffContent = "Disabled" };
                slider.Classes.Add("field-toggle");
                return slider;
            }

            var toggleWindow = new Avalonia.Controls.Window
            {
                Width = 300,
                Height = 240,
                Content = new Avalonia.Controls.StackPanel { Margin = new Avalonia.Thickness(16), Children = { Slider(true, true), Slider(false, true), Slider(true, false), Slider(false, false) } },
            };
            toggleWindow.Show();
            Dispatcher.UIThread.RunJobs();
            toggleWindow.CaptureRenderedFrame()?.Save(args[toggleShotIndex + 1]);
            return true;
        }

        var tubeShotIndex = Array.IndexOf(args, "--tube-screenshot");
        if (tubeShotIndex >= 0 && tubeShotIndex + 1 < args.Length)
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .WithBrandFont()
                .SetupWithoutStarting();
            var tube = new ViewModels.TubeTabViewModel(new ViewModels.MainWindowViewModel(), () => null);
            tube.Adopt(new Alcifra.Presentation.TubeShelfAnswer
            {
                Items =
                [
                    new() { Id = Guid.NewGuid(), Name = "Company", CanWrite = true, Videos =
                    [
                        new() { Id = Guid.NewGuid(), Name = "Annual keynote", Published = true, Description = "The year in review.", Tags = ["keynote", "2026"], PublishedAt = DateTimeOffset.UtcNow, CanEdit = true },
                        new() { Id = Guid.NewGuid(), Name = "Unfinished cut", CanEdit = true },
                    ] },
                    new() { Id = Guid.NewGuid(), Name = "Product", Videos =
                    [
                        new() { Id = Guid.NewGuid(), Name = "Annual keynote", Published = true, IsReference = true },
                    ] },
                ],
            });
            tube.Selected = tube.Rows[0];
            var tubeWindow = new Avalonia.Controls.Window { Width = 1100, Height = 560, Content = new TubeTab { DataContext = tube } };
            tubeWindow.Show();
            Dispatcher.UIThread.RunJobs();
            tubeWindow.CaptureRenderedFrame()?.Save(args[tubeShotIndex + 1]);
            return true;
        }

        return false;
    }
}
