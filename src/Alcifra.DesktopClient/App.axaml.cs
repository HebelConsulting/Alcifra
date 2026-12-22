using Alcifra.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.DesktopClient.Views;

namespace Alcifra.DesktopClient;

public partial class App : Application
{
    // What macOS's menu bar calls the application; without it, the toolkit's own name (#2190). In the constructor, because
    // the toolkit hands the name to macOS during platform setup, before Initialize runs.
    public App() => Name = Strings.DefaultProductName;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // macOS's application menu: without one of its own, the toolkit adds "About Avalonia" with its own dialog (#2190).
        var about = new NativeMenuItem(Strings.Get("AboutHeading"));
        about.Click += (_, _) => Services.Safe.Fire(ShowAboutAsync);
        NativeMenu.SetMenu(this, new NativeMenu { about });

        // The shipped design, built from the brand file rather than a generated dictionary (ADR 0990). Here and
        // not in OnFrameworkInitializationCompleted, so the headless verification hooks get it too.
        Services.ThemeApplier.InstallShipped(this);

        // A palette variant named for the process (Branding__Variant, #2319): the manual's capture wears it with no server
        // to ask, whatever its profiles name. A desktop in use follows its server's palette instead; an id the brand lacks
        // is logged.
        if (Environment.GetEnvironmentVariable("Branding__Variant") is { Length: > 0 } variant)
        {
            try
            {
                // Pinned, so a sign-in window that applies its profile's style later keeps it (ServerPalette.Pinned).
                Services.ServerPalette.Pin(new Alcifra.Theming.ThemeTokensReader.ThemeLoad(Alcifra.Theming.ThemeTokensReader.Of(variant), true, []));
                Services.ThemeApplier.Apply(Services.ServerPalette.Pinned!);
            }
            catch (ArgumentException e)
            {
                Services.DesktopLog.Warn("Branding__Variant: {Reason}", e.Message);
            }
        }
    }

    private async Task ShowAboutAsync()
    {
        // The server's version rides the About's pair (issue #2556). Read anonymously from the configured address,
        // because the application menu can be opened before anyone has signed in.
        var dialog = new Views.AboutDialog(await Services.ClientUpdate.ReadServerVersionAsync(DesktopClientOptions.ApiBaseUrl));
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } owner })
        {
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The remembered light/dark choice (ADR 0578), before any window is built so nothing renders in one
            // theme and repaints into the other.
            //
            // Inside this branch deliberately: the headless verification hooks have no desktop lifetime, so a
            // developer whose own client is set to Dark cannot make --screenshot render dark and quietly change
            // every figure in the user manual.
            Services.ThemeModeService.Apply(Services.ThemeModeService.Load());
            desktop.Exit += (_, _) => Services.NativeFileOpener.SweepTemp();

            ShowLogon(desktop);
        }

        // .alcifra as a file type (owner, 2026-12-03): registered where that is a runtime act (Windows' user registry,
        // a Linux user entry), declared in the bundle on macOS by the packaging. Best-effort, never fatal.
        Services.FileAssociation.Register();

        // …and handed over at RUNTIME (macOS open-file; Windows/macOS activations): the same flow, on the UI thread.
        // The platform's activation seam — TryGetFeature, NOT a type test on ApplicationLifetime: on macOS the
        // lifetime itself does not implement IActivatableLifetime (the platform registers one), so the type test
        // silently left the handler UNSUBSCRIBED and double-clicking an .alcifra did nothing (#385). 11.3's
        // Application.TryGetFeature takes the feature TYPE; the generic form is an extension elsewhere.
        if (TryGetFeature(typeof(Avalonia.Controls.ApplicationLifetimes.IActivatableLifetime))
            is Avalonia.Controls.ApplicationLifetimes.IActivatableLifetime activatable)
        {
            Services.DesktopLog.Debug("Desktop activation: supported ({Lifetime})", activatable.GetType().Name);
            activatable.Activated += (_, activated) =>
            {
                // Logged because this is the seam "double-clicking the archive does nothing" is decided at: did macOS
                // deliver a file-open to the RUNNING app, and as which kind of activation?
                Services.DesktopLog.Debug("Desktop activation: {Kind}", activated?.GetType().Name ?? "none");
                if (activated is Avalonia.Controls.ApplicationLifetimes.FileActivatedEventArgs files)
                {
                    foreach (var file in files.Files)
                    {
                        if (file is Avalonia.Platform.Storage.IStorageFile local
                            && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(local) is { } path
                            && path.EndsWith(Services.FileAssociation.Extension, StringComparison.OrdinalIgnoreCase))
                        {
                            Services.DesktopLog.Debug("Desktop activation: archive opened from the OS: {Path}", path);
                            // The logon window offers it (language before the PIN, as for a launch); a signed-in app opens it.
                            if (ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: Views.LogonWindow logon })
                            {
                                logon.OfferArchive(path);
                            }
                            else
                            {
                                Services.Safe.Fire(() => Services.ArchiveLaunch.OpenAndShowAsync(path));
                            }
                        }
                    }
                }
            };
        }
        else
        {
            Services.DesktopLog.Warn("Desktop activation is not available on this platform: an .alcifra opened from the OS will not reach this app");
        }

        SetMacDockIcon();

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// The workbench over an OPENED <c>.alcifra</c> archive (ADR 0961, owner 2026-12-03): the ordinary main window
    /// with nothing live — no heartbeat, no hub, no sign-in — its title naming the archive and saying read-only. The
    /// crash guard still applies; the card PIN prompt binds to THIS window (the open itself happened before it).
    /// </summary>
    public static void ShowArchiveWindow(Alcifra.ApiClient.Offline.ArchiveOpener.Opened opened)
    {
        var viewModel = new ViewModels.MainWindowViewModel();
        var window = new Views.MainWindow { DataContext = viewModel };
        window.Title = $"{opened.Name} — {Alcifra.Localization.Strings.Get("LogonOpenArchive").TrimEnd('…')}";
        Services.AppExceptions.Initialize(window, () => false, reconnect: () => Task.CompletedTask, returnToLogon: () => window.Close());
        HardwareKeys.CardSession.PinPrompt = async card => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            async () =>
            {
                var pinDialog = new Views.CardPinDialog(card);
                await pinDialog.ShowDialog(window);
                return pinDialog.Pin;
            });
        // An archive has no session to end, so its logout is its close — and the opened file's handle goes with it.
        viewModel.LogoutRequested += () => window.Close();
        window.Closed += (_, _) => opened.Handle.Dispose();

        // The card's departure closes what the archive's key opened (ADR 0832's guard, owner's walk 2026-12-03): in an
        // archive the WHOLE payload came out of that key, so every preview is closed — and nothing new renders until a
        // card proves itself again. The RETURN re-opens the archive's key envelope, which is the same PIN prompt the
        // live workbench shows when its restore re-renders through the card; a cancelled PIN leaves the content closed.
        viewModel.ReconfirmArchiveKey = () => opened.ReconfirmAsync(CancellationToken.None);
        var archiveCardWatcher = new Services.CardPresenceWatcher(
            () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                viewModel.ArchiveKeyPresent = false;
                viewModel.DiscardDecryptedContent(Alcifra.Localization.Strings.Get("CardRemovedContentClosed"));
            }),
            () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Services.Safe.Fire(async () =>
                {
                    if (await viewModel.EnsureArchiveKeyAsync())
                    {
                        await viewModel.RestoreContentClosedByCardRemovalAsync();
                    }
                });
            }));
        archiveCardWatcher.Start();
        window.Closed += (_, _) =>
        {
            archiveCardWatcher.Stop();
            archiveCardWatcher.Dispose();
        };

        window.Show();
        Services.Safe.Fire(() => viewModel.InitializeOpenedArchiveAsync(opened));
    }

    /// <summary>
    /// The workbench over a live-workbench lazy cache (ADR 1234): the ordinary main window, archive-like (no live
    /// session), with the cache's sealed working store behind Edit offline and Sync.
    /// </summary>
    public static void ShowOfflineCacheWindow(Alcifra.ApiClient.Offline.OfflineLazyCache cache)
    {
        var viewModel = new ViewModels.MainWindowViewModel();
        var window = new Views.MainWindow { DataContext = viewModel };
        window.Title = $"{cache.Identity.AnchorName} — {Alcifra.Localization.Strings.Get("OfflineWorkWindowTitle")}";
        Services.AppExceptions.Initialize(window, () => false, reconnect: () => Task.CompletedTask, returnToLogon: () => window.Close());
        HardwareKeys.CardSession.PinPrompt = async card => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            async () =>
            {
                var pinDialog = new Views.CardPinDialog(card);
                await pinDialog.ShowDialog(window);
                return pinDialog.Pin;
            });
        viewModel.LogoutRequested += () => window.Close();
        window.Closed += (_, _) => cache.Dispose();
        window.Show();
        Services.Safe.Fire(() => viewModel.InitializeOfflineCacheAsync(cache));
    }

    // The startup flow (ADR "Desktop logon window", login redesign slice B): show the logon window; on a
    // successful login open the main window (already authenticated) and close the logon; on logout return here.
    private static void ShowLogon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var logonVm = new LogonViewModel();
        // Render the logon window in the remembered language (ADR "Desktop UI localization"); the culture is
        // applied again at login so a just-changed selection takes effect for the main window.
        Alcifra.Localization.Culture.Apply(logonVm.SelectedLanguage?.Code);
        var logon = new LogonWindow { DataContext = logonVm };

        // Launched BY the association (or by any path argument): the .alcifra is OFFERED on this window, never opened
        // by itself — it must stay usable, so the language can be chosen before the PIN prompt (owner's walk,
        // 2026-12-03). Taken once: a later logon after signing out is not still holding the launch's file.
        if (Services.ArchiveLaunch.TakePendingArgument() is { } pending)
        {
            logonVm.OfferArchive(pending);
        }

        // The card PIN prompt for anything opened BEFORE a session's own window exists: the logon window's
        // "Open an archive…" AND a launch-by-association (the OS hands the .alcifra as a command-line argument) both
        // open a sealed archive with no session at all, and the archive's key envelope may be on a card (ADR 0832,
        // owner 2026-12-03). A signed-in main window and an archive window rebind it to themselves.
        HardwareKeys.CardSession.PinPrompt = async card => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            async () =>
            {
                var pinDialog = new Views.CardPinDialog(card);
                await pinDialog.ShowDialog(logon);
                return pinDialog.Pin;
            });
        logonVm.LoginSucceeded += (api, email) =>
        {
            Alcifra.Localization.Culture.Apply(logonVm.SelectedLanguage?.Code);

            // Persist a language the user explicitly chose on this logon window for system-written e-mail (#2472).
            // An unchanged picker does not overwrite a preference set on another client.
            if (logonVm.LanguageChosen && logonVm.SelectedLanguage?.Code is { } chosenLanguage)
            {
                Services.Safe.Fire(async () =>
                {
                    try
                    {
                        await api.Profile.SetMyPreferredLanguageAsync(chosenLanguage);
                    }
                    catch (Exception e)
                    {
                        Services.DesktopLog.Warn("Could not save preferred e-mail language: {Error}", e.Message);
                    }
                });
            }

            var viewModel = new MainWindowViewModel();
            // The environment strip (#501) comes from the profile the user just logged into — the same source
            // as its style, decided at the same moment.
            viewModel.EnvBanner.Set(logonVm.SelectedServer?.Environment);
            var window = new MainWindow { DataContext = viewModel };

            // Wire the crash guard (ADR "Desktop crash guard") to the new main window. The sign-in hook is what
            // lets a session that cannot be renewed escalate to a real login instead of only offering to quit.
            //
            // `returnToLogon` is what the modals' second button now does instead of quitting the app. It is
            // the LOGOUT command deliberately, not LoginCommand: LoginCommand re-runs the browser OAuth flow
            // against the server already configured, while what a disconnected user needs is the logon window
            // — the one place that lets them pick a different server. Logout also clears the session state and
            // raises LogoutRequested below, which stops the heartbeat and closes this window, so the whole
            // teardown stays the single path it already was.
            Services.AppExceptions.Initialize(
                window,
                () => viewModel.IsTenantAdmin,
                viewModel.ReconnectAsync,
                () => viewModel.LoginCommand.ExecuteAsync(null),
                () => viewModel.LogoutCommand.Execute(null));

            // The card PIN prompt (#1353, ADR 0832), owned by the window because a dialog needs one — ADR 0730's
            // "what the view supplies stays a callback": CardSession is a static reached from a content read,
            // and the window it must be modal over does not exist when that static is first touched.
            //
            // Dispatched to the UI thread rather than assumed to be on it: the funnel's await usually resumes
            // there, but "usually" is not a property to build a modal on, and InvokeAsync is a no-op when we
            // are already there.
            HardwareKeys.CardSession.PinPrompt = async card => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                async () =>
                {
                    // WHICH card, because the PIN is per card (#1500): with two tokens in the reader, asking
                    // for "the PIN" is asking a question the reader cannot answer, and a wrong answer
                    // decrements the named card's retry counter.
                    var pinDialog = new CardPinDialog(card);
                    await pinDialog.ShowDialog(window);
                    return pinDialog.Pin;
                });

            // The card leaving the reader discards what it decrypted (#1353 decision 2, ADR 0832). The user
            // stays signed in — the owner's refinement of that decision — so this closes CONTENT, not the
            // session: an unattended screen stops showing a decrypted document, and metadata browsing is
            // unaffected because none of it was ever enveloped.
            var cardWatcher = new Services.CardPresenceWatcher(
                () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    viewModel.DiscardDecryptedContent(
                        Alcifra.Localization.Strings.Get("CardRemovedContentClosed"))),
                // …and PUT IT BACK when the card returns (#1453). The placeholder above says "Put it back to
                // read again"; until this existed that was false — the document stayed closed until the reader
                // selected a different one. Re-rendering asks for the PIN again, which is correct: the key left
                // the machine and has to be presented again.
                () => Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => Services.Safe.Fire(viewModel.RestoreContentClosedByCardRemovalAsync)));
            cardWatcher.Start();

            // Signing out drops the card session with everything else: the login it holds is a live capability
            // on the user's own key, and leaving it open past their session would outlive the thing that
            // authorised it.
            viewModel.LogoutRequested += HardwareKeys.CardSession.Close;

            // And the browser-autofill bridge goes with the session it spoke for: a decrypting endpoint left open
            // after sign-out would answer for nobody.
            viewModel.LogoutRequested += Services.BrowserAutofill.Stop;

            // And the content funnel's authenticated client goes with it: a client left behind after the
            // session ends is the drift that left tabs holding a stale API client after sign-out.
            viewModel.LogoutRequested += () => Alcifra.ApiClient.ApiCore.Authenticated = null;

            // A session that ends is NOT a connectivity failure — the server is answering, it just will not
            // accept this session any more — so it gets its own modal, naming the server it happened on.
            Alcifra.ApiClient.RenewingAuthHandler.SessionEnded += Services.AppExceptions.ReportSessionEnded;

            // Background heartbeat (ADR "Desktop session reconnect"): while logged in, probe the server so an
            // idle disconnect surfaces the reconnect modal before the user's next action fails. Stopped on logout.
            var heartbeat = new Services.SessionHeartbeat(Services.AppExceptions.ReportConnectionLost);
            heartbeat.Start();

            // Logout returns to a fresh logon window and closes the main window.
            viewModel.LogoutRequested += () =>
            {
                cardWatcher.Stop();
                cardWatcher.Dispose();
                heartbeat.Stop();
                ShowLogon(desktop);
                window.Close();
            };

            desktop.MainWindow = window; // the main window is the app's main window before we drop the logon
            window.Show();
            logon.Close();
            // Safe.Fire, never a bare `_ =` (ADR 0275's discipline, #1077): the bootstrap reports its own
            // failures, and this wrapper is what catches anything it cannot — an async void that throws past
            // both is an app-killer, and a swallowed one is a workbench that silently says "Not logged in.".
            Services.Safe.Fire(() => viewModel.InitializeSessionAsync(api, email));
        };

        desktop.MainWindow = logon;
        logon.Show();
    }

    // The macOS Dock icon isn't driven by Window.Icon — set it from the embedded PNG via AppKit (best-effort,
    // no-op off macOS). See ADR "Desktop app icon".
    private static void SetMacDockIcon()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Alcifra.DesktopClient/Assets/icon.png"));
            var path = Path.Combine(Path.GetTempPath(), "alcifra-dock-icon.png");
            using (var file = File.Create(path))
            {
                stream.CopyTo(file);
            }

            MacDockIcon.TrySet(path);
        }
        catch
        {
            // Cosmetic only.
        }
    }
}
