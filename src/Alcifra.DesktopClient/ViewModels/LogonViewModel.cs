using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.Theming;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

// A UI language the client can run in (ADR "Desktop logon window"). The chosen code is remembered and applied
// as the UI culture at login (ADR "Desktop UI localization"), so the client runs in that language.

// Backs the startup logon window (ADR "Desktop logon window", login redesign slice B; profiles rework owner
// interview 2026-12-14/15; simplified logon window owner interview 2026-12-15): a PROFILE picker (a profile
// names a server and the account it signs in as), the selected profile's username (email) and server
// (name · URL) as read-only hints, a language picker, and Login. Profiles are maintained with Ctrl/Cmd+P
// (ProfileManagerWindow) — the logon window itself carries no New / Edit / Copy / Delete buttons. Login points
// the client at the selected profile's server's API-root URL, checks the server is reachable within ~10 s
// (else "No connection to the server. Retry later."), then runs the browser OAuth flow (the profile's username
// as login_hint, ADR 0930/#1774) and raises LoginSucceeded with an authenticated api client.
public sealed partial class LogonViewModel : ObservableObject
{
    // The Server/Profile records this view was built from; refreshed whenever a dialog changed the store.
    private ServerConfig _config;

    public ObservableCollection<ProfileRecord> Profiles { get; } = [];
    public IReadOnlyList<LanguageOption> Languages { get; } = Alcifra.Localization.Languages.Supported;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoginCommand))]
    private ProfileRecord? _selectedProfile;

    // The server the selected profile signs in to — derived from the store on every selection change, kept as a
    // property for the theme/palette/update paths and for the window's archive open (which names the server).
    public ServerRecord? SelectedServer { get; private set; }

    /// <summary>The read-only hint's server line: "ServerName · ServerUrl" for the selected profile, or empty
    /// when none.</summary>
    public string SelectedProfileServerText => SelectedServer is { } server
        ? $"{server.Name} · {server.ApiRootUrl}"
        : string.Empty;

    /// <summary>The read-only hint's account line: the profile's username (the account it signs in as), or the
    /// "no account yet" wording when the profile has not signed in yet.</summary>
    public string SelectedProfileUsernameText => SelectedProfile?.Username is { Length: > 0 } username
        ? username
        : Strings.Get("LogonNoUsername");

    [ObservableProperty]
    private LanguageOption? _selectedLanguage;
    [ObservableProperty] private string _status = string.Empty;

    /// <summary>Whether at least one sealed lazy cache is kept on this device (ADR 1234): offers the offline-copy button.</summary>
    [ObservableProperty] private bool _hasOfflineCopies;

    private bool _languageInitialised;
    private bool _languageChosen;

    /// <summary>True when the user changed the language picker on this logon window (#2472).</summary>
    public bool LanguageChosen => _languageChosen;

    partial void OnSelectedLanguageChanged(LanguageOption? value)
    {
        if (_languageInitialised && value is not null)
        {
            _languageChosen = true;
        }
    }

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
    // The first parameter is the login_hint (the profile's username/email) so the browser login pre-fills it; the
    // token lets a retry cancel a stuck browser flow.
    public Func<string?, CancellationToken, Task<AuthResult?>> Authenticate { get; set; } =
        (hint, ct) => new OidcLoopbackAuthenticator().AuthenticateAsync(forceLogin: true, loginHint: hint, cancellationToken: ct);

    // Raised on a successful login with an authenticated api client + the resolved email; the app then opens the
    // main window.
    public event Action<AlcifraApiClient, string>? LoginSucceeded;

    // The pre-seeded public demo server (issue #269) — offered as the first-run default so a fresh client
    // points at the live demo out of the box. Only ever seeded on an empty config; never overrides an existing
    // saved preference. The host is the brand's (ADR 0994), so a white-label build offers its own demo. The
    // shipped Demo profile is named after and signs in as the demo administrator (owner interview 2026-12-15);
    // no Local profile is seeded, and an existing Demo profile with no username yet is backfilled with this account.
    public static string DemoServerName => Alcifra.Theming.Brand.Shipped.Distribution.Domains.Demo;
    public static string DemoServerUrl => $"https://{DemoServerName}";
    public static string DemoAccount => $"admin@{DemoServerName}";

    public LogonViewModel()
    {
        _config = ServerProfileStore.Load();
        if (_config.Servers.Count == 0 && _config.Profiles.Count == 0)
        {
            // First run: seed the public Demo server and its profile with the demo administrator account
            // (ADR "Desktop logon window", issue #269; simplified logon window, 2026-12-15). No Local profile
            // is seeded — a local server is added through Ctrl/Cmd+P when needed.
            var demo = new ServerRecord { Name = DemoServerName, ApiRootUrl = DemoServerUrl };
            _config.Servers.Add(demo);
            // Named after its account: the profile picker shows the username the profile signs in as.
            var demoProfile = new ProfileRecord { Name = DemoAccount, Username = DemoAccount, ServerId = demo.Id };
            _config.Profiles.Add(demoProfile);
            _config.LastProfile = demoProfile.Id;
            ServerProfileStore.Save(_config);
        }
        else
        {
            // Backfill: an existing Demo profile that has never signed in gets the shipped demo account. Other
            // profiles (including a previously seeded Local one) are left alone. A profile still carrying the old
            // shipped server name follows the account once it has it (owner refinement 2026-12-15).
            var changed = false;
            foreach (var profile in _config.Profiles)
            {
                if (ServerProfileStore.ServerOf(_config, profile) is { } server
                    && string.Equals(server.ApiRootUrl.TrimEnd('/'), DemoServerUrl, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(profile.Username))
                    {
                        profile.Username = DemoAccount;
                        changed = true;
                    }

                    if (string.Equals(profile.Name, DemoServerName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(profile.Username, DemoAccount, StringComparison.Ordinal)
                        && _config.Profiles.All(p => p.Id == profile.Id || !string.Equals(p.Name, DemoAccount, StringComparison.OrdinalIgnoreCase)))
                    {
                        profile.Name = DemoAccount;
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                ServerProfileStore.Save(_config);
            }
        }

        foreach (var profile in _config.Profiles)
        {
            Profiles.Add(profile);
        }

        SelectedProfile = ServerProfileStore.LastSelectedProfile(_config);
        SelectedLanguage = Languages.FirstOrDefault(l => l.Code == _config.LastLanguage) ?? Languages[0];
        _languageInitialised = true;
        HasOfflineCopies = LazyCacheStores.List().Count > 0;
    }

    // Reloads the profile picker from the store after a profile dialog or the manager closed (the logon window's
    // New/Edit/Copy/Delete buttons and Ctrl/Cmd+P) — without replacing the VM (which would drop the
    // LoginSucceeded subscription). The selected profile is kept by its stable id where it still exists.
    public void RefreshProfiles()
    {
        var previousId = SelectedProfile?.Id;
        _config = ServerProfileStore.Load();
        Profiles.Clear();
        foreach (var profile in _config.Profiles)
        {
            Profiles.Add(profile);
        }

        var selected = (previousId is { } id ? Profiles.FirstOrDefault(p => p.Id == id) : null)
            ?? ServerProfileStore.LastSelectedProfile(_config);
        // Assigning the same id but a new record instance must still refresh the hint/theme/update paths.
        SelectedProfile = null;
        SelectedProfile = selected;
    }

    // Called by the window once it's shown: enables the network-backed update check and runs an initial one for
    // the pre-selected deployment (issue #271).
    public void Activate()
    {
        _activated = true;
        HasOfflineCopies = LazyCacheStores.List().Count > 0;
        _ = CheckForUpdatesAsync();
    }

    partial void OnSelectedProfileChanged(ProfileRecord? value)
    {
        SelectedServer = ServerProfileStore.ServerOf(_config, value);
        OnPropertyChanged(nameof(SelectedServer));
        OnPropertyChanged(nameof(SelectedProfileServerText));
        OnPropertyChanged(nameof(SelectedProfileUsernameText));

        // The style belongs to the SERVER (ADR 0578), so it changes here rather than after signing in: picking
        // a customer's deployment shows their colours from the logon window onward, which is also the only
        // point at which it can be shown before there is a workbench to show it in.
        //
        // A style that no longer resolves falls back without an error dialog — a colour scheme is never worth
        // interrupting somebody's work over — but not without trace. This client has no logger at all
        // (issue #499), so stderr is the whole of it for now, and it reaches nobody in a packaged build. What
        // IS answerable meanwhile is the server manager, whose Style field then reads the shipped design's
        // name rather than the missing one.
        foreach (var note in ThemeApplier.Apply(SelectedServer?.Theme))
        {
            // Warning, not Error: falling back to the shipped design is a degraded outcome, not a failure —
            // but it is exactly the kind of silent degradation somebody later asks about (ADR 0613).
            Services.DesktopLog.Warn("Style not applied as configured: {Note}", note);
        }

        // No style chosen: the SERVER's palette (#2319), as soon as the server answers; until then the shipped design.
        if (SelectedServer is { } server && Services.ServerPalette.Follows(server.Theme))
        {
            _ = FollowServerPaletteAsync(server);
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

        var server = SelectedServer;
        if (server is null || string.IsNullOrWhiteSpace(server.ApiRootUrl))
        {
            return;
        }

        try
        {
            var info = await UpdateCheck(server.ApiRootUrl.TrimEnd('/'), cts.Token);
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

    private bool CanLogin => SelectedProfile is not null && SelectedServer is not null && !Busy;

    // AllowConcurrentExecutions so the re-enabled button can start a fresh attempt while a stuck one is still
    // (logically) in flight — otherwise the command disables itself for the whole run and Busy=false wouldn't
    // re-enable it (ADR "Desktop logon button re-enable").
    [RelayCommand(CanExecute = nameof(CanLogin), AllowConcurrentExecutions = true)]
    private async Task Login()
    {
        if (SelectedProfile is not { } profile || SelectedServer is not { } server)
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
        DesktopClientOptions.ApiBaseUrl = server.ApiRootUrl.TrimEnd('/');
        Persist(profile);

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
            var hint = profile.Username is { Length: > 0 } username ? username.Trim() : null;
            var authTask = Authenticate(hint, cts.Token);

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
            // canonical where the profile held an alias, and a profile with no username yet gets one here.
            var canonical = (result.Email ?? profile.Username)?.Trim() ?? string.Empty;
            if (canonical.Length > 0)
            {
                profile.Username = canonical;
                RememberUsername(profile.Id, canonical);
                OnPropertyChanged(nameof(SelectedProfileUsernameText));
            }

            LoginSucceeded?.Invoke(AlcifraApiClient.SignedIn(result), canonical);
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
    // meanwhile (the cached archive signing keys) survives.
    private static void RememberUsername(Guid profileId, string username)
    {
        var cfg = ServerProfileStore.Load();
        if (cfg.Profiles.FirstOrDefault(p => p.Id == profileId) is { } profile)
        {
            profile.Username = username;
            ServerProfileStore.Save(cfg);
        }
    }

    private void Persist(ProfileRecord profile)
    {
        var cfg = ServerProfileStore.Load();
        cfg.LastProfile = profile.Id;
        cfg.LastLanguage = SelectedLanguage?.Code;
        ServerProfileStore.Save(cfg);
    }

    // A quick reachability probe: the server's OIDC discovery document, bounded by the caller's timeout token.

    private async Task FollowServerPaletteAsync(Services.ServerRecord server)
    {
        if (await Services.ServerPalette.ReadAsync(server.ApiRootUrl) is { } palette
            && SelectedServer?.Id == server.Id && Services.ServerPalette.Follows(server.Theme))
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Services.ThemeApplier.Apply(palette));
        }
    }
}
