using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Alcifra.DesktopClient.Services;
using Alcifra.Theming;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

// A UI language the client can run in (ADR "Desktop logon window"). The chosen code is remembered and applied
// as the UI culture at login (ADR "Desktop UI localization"), so the client runs in that language.

// Backs the startup logon window (ADR "Desktop logon window", login redesign slice B): a username (email), a
// server dropdown, a language dropdown, and Login. Login points the client at the chosen server's
// API-root URL, checks the server is reachable within ~10 s (else "No connection to the server. Retry later."),
// then runs the browser OAuth flow and raises LoginSucceeded with an authenticated api client.
public sealed partial class LogonViewModel : ObservableObject
{
    public ObservableCollection<ServerProfile> Servers { get; } = [];
    public IReadOnlyList<LanguageOption> Languages { get; } = Alcifra.Localization.Languages.Supported;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoginCommand))]
    private ServerProfile? _selectedServer;

    [ObservableProperty]
    private LanguageOption? _selectedLanguage;
    [ObservableProperty] private string _username = string.Empty;
    [ObservableProperty] private string _status = string.Empty;

    /// <summary>
    /// An <c>.alcifra</c> the app was launched with (a file association hands it as an argument): OFFERED here, never
    /// opened by itself — the logon window stays usable, so the language can be chosen before the PIN prompt (owner's
    /// walk, 2026-12-03). Null when there is none.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingArchive))]
    [NotifyPropertyChangedFor(nameof(PendingArchiveText))]
    private string? _pendingArchivePath;

    public bool HasPendingArchive => PendingArchivePath is not null;

    /// <summary>The offered archive's file name, for the line above its Open button.</summary>
    public string PendingArchiveText => PendingArchivePath is { } path
        ? string.Format(Strings.Get("LogonArchivePending"), Path.GetFileName(path))
        : string.Empty;

    /// <summary>Offers the archive a launch or an activation handed over; the user opens it with the button.</summary>
    public void OfferArchive(string path) => PendingArchivePath = path;

    // Self-update notice for the selected deployment (issue #271), shown above the Login button: a message plus,
    // when a build is offered, a clickable download link.
    [ObservableProperty] private string _updateStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateLink))]
    [NotifyCanExecuteChangedFor(nameof(OpenDownloadCommand))]
    private string? _updateDownloadUrl;

    public bool HasUpdateLink => !string.IsNullOrEmpty(UpdateDownloadUrl);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoginCommand))]
    private bool _busy;

    // Supersedes an in-flight sign-in when the user clicks Log in again (ADR "Desktop logon button re-enable"):
    // cancelling it frees the OAuth loopback listener/port so a retry can start cleanly.
    private CancellationTokenSource? _loginCts;

    // Supersedes an in-flight update check when the selected deployment changes (issue #271).
    private CancellationTokenSource? _updateCts;

    // The update check hits the network, so it stays dormant until the window Activate()s it — otherwise a unit
    // test that constructs the VM would fire a real request before it can override the UpdateCheck seam.
    private bool _activated;

    // How long a browser sign-in may stall before the Log in button is re-enabled for a retry. Overridable in
    // tests so the re-enable path doesn't take a real 10 s.
    internal TimeSpan ReenableDelay { get; set; } = TimeSpan.FromSeconds(10);

    // Injectable seams so a test can drive Login without a real server / browser.
    public Func<string, CancellationToken, Task<bool>> ReachabilityCheck { get; set; } = ServerReachability.CheckAsync;
    // The self-update check for the selected deployment (issue #271) — injectable so a test needn't hit a real
    // download area.
    public Func<string, CancellationToken, Task<UpdateInfo?>> UpdateCheck { get; set; } = ClientUpdate.CheckAsync;
    // The first parameter is the login_hint (the entered username/email) so the browser login pre-fills it; the
    // token lets a retry cancel a stuck browser flow.
    public Func<string?, CancellationToken, Task<AuthResult?>> Authenticate { get; set; } =
        (hint, ct) => new OidcLoopbackAuthenticator().AuthenticateAsync(forceLogin: true, loginHint: hint, cancellationToken: ct);

    // Raised on a successful login with an authenticated api client + the resolved email; the app then opens the
    // main window.
    public event Action<AlcifraApiClient, string>? LoginSucceeded;

    // The pre-seeded public demo server (issue #269) — offered as the first-run default so a fresh client
    // points at the live demo out of the box. Only ever seeded on an empty config; never overrides an existing
    // saved preference. The host is the brand's (ADR 0994), so a white-label build offers its own demo.
    public static string DemoServerName => Alcifra.Theming.Brand.Shipped.Distribution.Domains.Demo;
    public static string DemoServerUrl => $"https://{DemoServerName}";

    public LogonViewModel()
    {
        var cfg = ServerProfileStore.Load();
        if (cfg.Servers.Count == 0)
        {
            // First run: seed the public Demo server (the default) plus a Local one for dev, so the app is
            // usable out of the box (ADR "Desktop logon window", issue #269). Demo is first, so it's the default
            // selection when no LastServer is remembered yet.
            cfg.Servers.Add(new ServerProfile { Name = DemoServerName, ApiRootUrl = DemoServerUrl });
            cfg.Servers.Add(new ServerProfile { Name = "Local", ApiRootUrl = DesktopClientOptions.ApiBaseUrl });
            ServerProfileStore.Save(cfg);
        }

        foreach (var t in cfg.Servers)
        {
            Servers.Add(t);
        }

        // The username is the PROFILE's (the phone's model: a profile is server + user). The legacy single
        // LastUsername seeds the last-used profile ONCE, then never presets anything again.
        if (cfg.Servers.FirstOrDefault(t => string.Equals(t.Name, cfg.LastServer, StringComparison.OrdinalIgnoreCase)) is { Username: null or "" } lastProfile
            && cfg.LastUsername is { Length: > 0 } legacyUsername)
        {
            lastProfile.Username = legacyUsername;
            ServerProfileStore.Save(cfg);
        }

        SelectedServer = Servers.FirstOrDefault(t => string.Equals(t.Name, cfg.LastServer, StringComparison.OrdinalIgnoreCase)) ?? Servers.FirstOrDefault();
        SelectedLanguage = Languages.FirstOrDefault(l => l.Code == cfg.LastLanguage) ?? Languages[0];
    }

    // Reloads the server dropdown from the config after the manager was opened (Ctrl/Cmd+P), keeping the selected
    // one where possible — without replacing the VM (which would drop the LoginSucceeded subscription).
    public void RefreshServers()
    {
        var previous = SelectedServer?.Name;
        var cfg = ServerProfileStore.Load();
        Servers.Clear();
        foreach (var t in cfg.Servers)
        {
            Servers.Add(t);
        }

        SelectedServer = Servers.FirstOrDefault(t => string.Equals(t.Name, previous, StringComparison.OrdinalIgnoreCase)) ?? Servers.FirstOrDefault();
    }

    // Called by the window once it's shown: enables the network-backed update check and runs an initial one for
    // the pre-selected deployment (issue #271).
    public void Activate()
    {
        _activated = true;
        _ = CheckForUpdatesAsync();
    }

    partial void OnSelectedServerChanged(ServerProfile? value)
    {
        // The profile's own username presets the field (the phone's model: choosing a profile presets its user).
        // Switching never SAVES the field — Persist() runs on a sign-in; a value typed and then abandoned belongs
        // to no profile. A profile with none presets nothing, rather than keeping the previous one's.
        Username = value?.Username ?? string.Empty;

        // The style belongs to the SERVER (ADR 0578), so it changes here rather than after signing in: picking
        // a customer's deployment shows their colours from the logon window onward, which is also the only
        // point at which it can be shown before there is a workbench to show it in.
        //
        // A style that no longer resolves falls back without an error dialog — a colour scheme is never worth
        // interrupting somebody's work over — but not without trace. This client has no logger at all
        // (issue #499), so stderr is the whole of it for now, and it reaches nobody in a packaged build. What
        // IS answerable meanwhile is the server manager, whose Style field then reads the shipped design's
        // name rather than the missing one.
        foreach (var note in ThemeApplier.Apply(value?.Theme))
        {
            // Warning, not Error: falling back to the shipped design is a degraded outcome, not a failure —
            // but it is exactly the kind of silent degradation somebody later asks about (ADR 0613).
            Services.DesktopLog.Warn("Style not applied as configured: {Note}", note);
        }

        // No style chosen: the SERVER's palette (#2319), as soon as the server answers; until then the shipped design.
        if (value is not null && Services.ServerPalette.Follows(value.Theme))
        {
            _ = FollowServerPaletteAsync(value);
        }

        if (_activated)
        {
            _ = CheckForUpdatesAsync();
        }
    }

    // Best-effort self-update check for the selected deployment: compare the running client with the build the
    // server offers and surface a notice + download link above the Login button (issue #271).
    internal async Task CheckForUpdatesAsync()
    {
        _updateCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateCts = cts;

        UpdateStatus = string.Empty;
        UpdateDownloadUrl = null;

        var profile = SelectedServer;
        if (profile is null || string.IsNullOrWhiteSpace(profile.ApiRootUrl))
        {
            return;
        }

        try
        {
            var info = await UpdateCheck(profile.ApiRootUrl.TrimEnd('/'), cts.Token);
            if (cts.IsCancellationRequested || info is null)
            {
                return;
            }

            switch (info.Kind)
            {
                case ClientUpdateKind.UpdateAvailable:
                    UpdateStatus = string.Format(Strings.Get("LogonUpdateAvailable"), info.OfferedVersion);
                    UpdateDownloadUrl = info.DownloadUrl;
                    break;
                case ClientUpdateKind.Inconclusive:
                    UpdateStatus = Strings.Get("LogonUpdateInconclusive");
                    UpdateDownloadUrl = info.DownloadUrl;
                    break;
                default:
                    // Up to date — no notice.
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer check.
        }
        catch (Exception)
        {
            // The update check is best-effort; never block or disrupt login.
        }
    }

    [RelayCommand(CanExecute = nameof(HasUpdateLink))]
    private void OpenDownload()
    {
        if (!string.IsNullOrEmpty(UpdateDownloadUrl))
        {
            SystemBrowser.Open(UpdateDownloadUrl);
        }
    }

    private bool CanLogin => SelectedServer is not null && !Busy;

    // AllowConcurrentExecutions so the re-enabled button can start a fresh attempt while a stuck one is still
    // (logically) in flight — otherwise the command disables itself for the whole run and Busy=false wouldn't
    // re-enable it (ADR "Desktop logon button re-enable").
    [RelayCommand(CanExecute = nameof(CanLogin), AllowConcurrentExecutions = true)]
    private async Task Login()
    {
        if (SelectedServer is null)
        {
            return;
        }

        // Supersede any in-flight sign-in — cancelling it frees the OAuth loopback listener so this attempt's
        // browser flow can bind the port (ADR "Desktop logon button re-enable").
        _loginCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loginCts = cts;

        Busy = true;
        Status = Strings.Get("StConnecting");
        DesktopClientOptions.ApiBaseUrl = SelectedServer.ApiRootUrl.TrimEnd('/');
        Persist();

        try
        {
            bool reachable;
            try
            {
                using var reachCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                reachCts.CancelAfter(TimeSpan.FromSeconds(10));
                reachable = await ReachabilityCheck(DesktopClientOptions.ApiBaseUrl, reachCts.Token);
            }
            catch (OperationCanceledException) when (!cts.IsCancellationRequested)
            {
                reachable = false;
            }
            catch (HttpRequestException)
            {
                reachable = false;
            }

            if (cts.IsCancellationRequested)
            {
                return; // superseded by a retry
            }

            if (!reachable)
            {
                Status = Strings.Get("StNoConnection");
                return;
            }

            Status = Strings.Get("StOpeningBrowser");
            var authTask = Authenticate(string.IsNullOrWhiteSpace(Username) ? null : Username.Trim(), cts.Token);

            // Re-enable the Log in button after ReenableDelay so a stuck browser sign-in (an error page, a closed
            // tab) can be retried without restarting the client. The sign-in keeps running until it completes or
            // a retry supersedes it (which cancels this cts, unblocking the loopback listener).
            var elapsed = await Task.WhenAny(authTask, Task.Delay(ReenableDelay, cts.Token));
            if (elapsed != authTask && !cts.IsCancellationRequested)
            {
                Busy = false;
                Status = Strings.Get("StStillWaiting");
            }

            var result = await authTask;
            if (cts.IsCancellationRequested)
            {
                return; // superseded by a retry
            }

            if (result is null)
            {
                Status = Strings.Get("StSignInFailed");
                return;
            }

            // The profile keeps the account that ACTUALLY signed in — the phone's rule: the id token's email is
            // canonical where the field held an alias, and a profile with no username yet gets one here.
            if (SelectedServer is { } signedIn && (result.Email ?? Username).Trim() is { Length: > 0 } username)
            {
                signedIn.Username = username;
                RememberUsername(signedIn.Name, username);
            }

            LoginSucceeded?.Invoke(AlcifraApiClient.SignedIn(result), result.Email ?? Username);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a retry — the new attempt owns the UI now.
        }
        catch (Exception e)
        {
            if (!cts.IsCancellationRequested)
            {
                Status = string.Format(Strings.Get("StErrSignIn"), e.Message);
            }
        }
        finally
        {
            cts.Cancel(); // stop this attempt's re-enable delay
            if (_loginCts == cts)
            {
                Busy = false;
                _loginCts = null;
            }
        }
    }

    // Writes the account onto its profile in the STORE — a fresh load, so whatever else changed the file
    // meanwhile (the cached archive signing keys) survives; the legacy fields are Persist()'s business.
    private static void RememberUsername(string profileName, string username)
    {
        var cfg = ServerProfileStore.Load();
        if (cfg.Servers.FirstOrDefault(t => string.Equals(t.Name, profileName, StringComparison.OrdinalIgnoreCase)) is { } profile)
        {
            profile.Username = username;
            ServerProfileStore.Save(cfg);
        }
    }

    private void Persist()
    {
        var cfg = ServerProfileStore.Load();
        cfg.LastServer = SelectedServer?.Name;
        cfg.LastUsername = Username;
        cfg.LastLanguage = SelectedLanguage?.Code;
        ServerProfileStore.Save(cfg);
    }

    // A quick reachability probe: the server's OIDC discovery document, bounded by the caller's timeout token.

    private async Task FollowServerPaletteAsync(Services.ServerProfile profile)
    {
        if (await Services.ServerPalette.ReadAsync(profile.ApiRootUrl) is { } palette
            && ReferenceEquals(SelectedServer, profile) && Services.ServerPalette.Follows(profile.Theme))
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Services.ThemeApplier.Apply(palette));
        }
    }
}
