using CommunityToolkit.Mvvm.Input;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.UiEndToEndTests;

// The startup logon window VM (ADR "Desktop logon window", login redesign slice B; profiles rework owner
// interview 2026-12-14/15) — pure logic, no server or browser (the reachability + OAuth steps are injectable
// seams): auto-seed a default profile, show the "no connection" message when the server is unreachable, show
// the selected profile's server + username as a read-only hint, and fire LoginSucceeded + remember the
// profile/language on success.
[Collection(UiCollection.Name)]
public sealed class DesktopLogonTests : IDisposable
{
    // A sign-in now records its session for the server (2026-10-23), and that persists the refresh token: never into
    // the developer's keychain.
    private readonly ISecretStore? _secrets = SecretStores.Override;

    public DesktopLogonTests() => SecretStores.Override = new InMemorySecretStore();

    public void Dispose() => SecretStores.Override = _secrets;

    [Fact]
    public async Task Auto_seeds_shows_no_connection_and_logs_in()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            var vm = new LogonViewModel();

            // Auto-seeded the public Demo deployment (the default) plus a Local one — each with a profile of its
            // own; English selected (issue #269). The old server + username fields are gone: the picker lists
            // profiles and the selected profile's server + username are a read-only hint.
            Assert.Equal(2, vm.Profiles.Count);
            Assert.Equal(LogonViewModel.DemoServerName, vm.Profiles[0].Name); // the brand's demo domain (ADR 0994)
            Assert.Equal("Local", vm.Profiles[1].Name);
            Assert.NotNull(vm.SelectedProfile);
            Assert.Equal(LogonViewModel.DemoServerName, vm.SelectedProfile!.Name); // Demo is the first-run default
            Assert.Equal(LogonViewModel.DemoServerUrl, vm.SelectedServer!.ApiRootUrl);
            Assert.Equal(LogonViewModel.DemoServerName, vm.SelectedProfileServerText);
            Assert.Equal(Strings.Get("LogonNoUsername"), vm.SelectedProfileUsernameText);
            Assert.Equal("en", vm.SelectedLanguage!.Code);
            Assert.True(vm.CanDeleteProfile); // two profiles exist, so Delete is offered; the last one is guarded

            // Server unreachable → the "No connection" message, and no login.
            var fired = false;
            vm.LoginSucceeded += (_, _) => fired = true;
            vm.ReachabilityCheck = (_, _) => Task.FromResult(false);
            await ((IAsyncRelayCommand)vm.LoginCommand).ExecuteAsync(null);
            Assert.Contains("No connection", vm.Status);
            Assert.False(fired);
            Assert.False(vm.Busy);

            // Reachable + a token → LoginSucceeded fires with the api client + email; the choices persist.
            vm.SelectedProfile = vm.Profiles.First(p => p.Name == "Local");
            Assert.Equal("Local", vm.SelectedProfileServerText);
            vm.SelectedProfile!.Username = "user@example.com";
            vm.SelectedLanguage = vm.Languages.First(l => l.Code == "de");
            vm.ReachabilityCheck = (_, _) => Task.FromResult(true);
            string? passedHint = null;
            vm.Authenticate = (hint, _) =>
            {
                passedHint = hint;
                return Task.FromResult<AuthResult?>(
                    new AuthResult("token", "user@example.com"));
            };
            AlcifraApiClient? gotApi = null;
            string? gotEmail = null;
            vm.LoginSucceeded += (api, email) => { gotApi = api; gotEmail = email; };
            await ((IAsyncRelayCommand)vm.LoginCommand).ExecuteAsync(null);

            Assert.NotNull(gotApi);
            Assert.Equal("user@example.com", gotEmail);
            Assert.Equal("user@example.com", passedHint); // the profile's username flows through as the login_hint

            var cfg = ServerProfileStore.Load();
            Assert.Equal(vm.SelectedProfile!.Id, cfg.LastProfile);
            Assert.Equal("user@example.com", cfg.Profiles.First(p => p.Name == "Local").Username);
            Assert.Equal("de", cfg.LastLanguage);

            // A fresh VM restores the remembered profile and language; its read-only hint shows the account.
            var reopened = new LogonViewModel();
            Assert.Equal("Local", reopened.SelectedProfile!.Name);
            Assert.Equal("user@example.com", reopened.SelectedProfileUsernameText);
            Assert.Equal("de", reopened.SelectedLanguage!.Code);
        }
        finally
        {
            ServerProfileStore.PathOverride = null;
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    // Choosing a profile shows ITS account in the read-only hint; switching alone saves NOTHING.
    [Fact]
    public void Switching_a_profile_shows_its_own_username_and_saves_nothing()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            var annaServer = new ServerRecord { Name = "Anna", ApiRootUrl = "https://anna.example" };
            var tomServer = new ServerRecord { Name = "Tom", ApiRootUrl = "https://tom.example" };
            var anna = new ProfileRecord { Name = "Anna", Username = "anna@example.com", ServerId = annaServer.Id };
            var tom = new ProfileRecord { Name = "Tom", Username = "tom@example.com", ServerId = tomServer.Id };
            ServerProfileStore.Save(new ServerConfig
            {
                Servers = [annaServer, tomServer],
                Profiles = [anna, tom],
                LastProfile = anna.Id,
            });

            var vm = new LogonViewModel();
            Assert.Equal("anna@example.com", vm.SelectedProfileUsernameText);
            Assert.Equal("Anna", vm.SelectedProfileServerText);

            vm.SelectedProfile = vm.Profiles.First(p => p.Name == "Tom");
            Assert.Equal("tom@example.com", vm.SelectedProfileUsernameText);
            Assert.Equal("Tom", vm.SelectedProfileServerText);

            vm.SelectedProfile = vm.Profiles.First(p => p.Name == "Anna");
            Assert.Equal("anna@example.com", vm.SelectedProfileUsernameText);

            // Switching saved nothing: the stored last profile and usernames are as before.
            var stored = ServerProfileStore.Load();
            Assert.Equal(anna.Id, stored.LastProfile);
            Assert.Equal("anna@example.com", stored.Profiles.First(p => p.Name == "Anna").Username);
            Assert.Equal("tom@example.com", stored.Profiles.First(p => p.Name == "Tom").Username);
        }
        finally
        {
            ServerProfileStore.PathOverride = null;
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    // A successful sign-in stores the account that ACTUALLY signed in on its profile — the phone's rule: the id
    // token's email is canonical where the profile held an alias. A fresh VM then shows it in the hint.
    [Fact]
    public async Task A_successful_sign_in_stores_the_resolved_email_on_its_profile()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            var localServer = new ServerRecord { Name = "Local", ApiRootUrl = "http://localhost:8080" };
            var local = new ProfileRecord { Name = "Local", ServerId = localServer.Id };
            ServerProfileStore.Save(new ServerConfig
            {
                Servers = [localServer],
                Profiles = [local],
                LastProfile = local.Id,
            });

            var vm = new LogonViewModel();
            Assert.Equal(Strings.Get("LogonNoUsername"), vm.SelectedProfileUsernameText);
            string? passedHint = "not-called";
            vm.ReachabilityCheck = (_, _) => Task.FromResult(true);
            vm.Authenticate = (hint, _) =>
            {
                passedHint = hint;
                return Task.FromResult<AuthResult?>(new AuthResult("token", "canonical@example.com"));
            };
            await ((IAsyncRelayCommand)vm.LoginCommand).ExecuteAsync(null);

            // No username on the profile yet → nothing sent as login_hint; the result's email becomes the profile's.
            Assert.Null(passedHint);
            var stored = ServerProfileStore.Load();
            Assert.Equal("canonical@example.com", stored.Profiles.First(p => p.Name == "Local").Username);
            Assert.Equal("canonical@example.com", vm.SelectedProfileUsernameText);

            var reopened = new LogonViewModel();
            Assert.Equal("canonical@example.com", reopened.SelectedProfileUsernameText);
        }
        finally
        {
            ServerProfileStore.PathOverride = null;
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    // Compatibility: a pre-profile servers.json (one old ServerProfile row per server) migrates SILENTLY — each
    // row becomes a Server record + a Profile of the same name, and the legacy global LastUsername seeds the
    // last-used profile ONCE when it carries no account.
    [Fact]
    public void The_legacy_global_username_seeds_the_last_used_profile()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            File.WriteAllText(tmp, """
                {
                  "Servers": [
                    { "Name": "Local", "Username": null, "ApiRootUrl": "http://localhost:8080", "Theme": null, "Environment": "", "ArchiveSigningKeysPem": [] }
                  ],
                  "LastServer": "Local",
                  "LastUsername": "legacy@example.com",
                  "LastLanguage": "de"
                }
                """);

            var vm = new LogonViewModel();
            Assert.Equal("legacy@example.com", vm.SelectedProfileUsernameText);
            Assert.Equal("Local", vm.SelectedProfileServerText);
            Assert.Equal("de", vm.SelectedLanguage!.Code);

            var stored = ServerProfileStore.Load();
            Assert.Equal("legacy@example.com", stored.Profiles.First(p => p.Name == "Local").Username);
            // Migrated on disk into the new shape.
            Assert.Contains("\"Profiles\"", File.ReadAllText(tmp));
        }
        finally
        {
            ServerProfileStore.PathOverride = null;
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    // The self-update check (issue #271) surfaces a newer client with a download link above Login, says nothing
    // when up to date, and shows the "don't install" wording for an inconclusive (dev-SHA) comparison.
    [Fact]
    public async Task Update_check_surfaces_a_newer_client()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            var vm = new LogonViewModel();

            // A strictly-newer build → a notice naming the version + a working download link.
            vm.UpdateCheck = (_, _) => Task.FromResult<UpdateInfo?>(
                new UpdateInfo("2.0.0", "https://demo/download/clients/macos/Alcifra-2.0.0-x64.dmg", ClientUpdateKind.UpdateAvailable));
            await vm.CheckForUpdatesAsync();
            Assert.Equal(string.Format(Strings.Get("LogonUpdateAvailable"), "2.0.0"), vm.UpdateStatus);
            Assert.True(vm.HasUpdateLink);
            Assert.True(vm.OpenDownloadCommand.CanExecute(null));

            // Up to date → no notice, no link.
            vm.UpdateCheck = (_, _) => Task.FromResult<UpdateInfo?>(new UpdateInfo("1.0.0", "x", ClientUpdateKind.UpToDate));
            await vm.CheckForUpdatesAsync();
            Assert.Equal("", vm.UpdateStatus);
            Assert.False(vm.HasUpdateLink);
            Assert.False(vm.OpenDownloadCommand.CanExecute(null));

            // Inconclusive (a git short-SHA on one side) → the "don't install until advised" wording, still linked.
            vm.UpdateCheck = (_, _) => Task.FromResult<UpdateInfo?>(new UpdateInfo("a1b2c3d", "y", ClientUpdateKind.Inconclusive));
            await vm.CheckForUpdatesAsync();
            Assert.Equal(Strings.Get("LogonUpdateInconclusive"), vm.UpdateStatus);
            Assert.True(vm.HasUpdateLink);
        }
        finally
        {
            ServerProfileStore.PathOverride = null;
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    // A stuck browser sign-in must not wedge the client (ADR "Desktop logon button re-enable"): after the
    // re-enable delay the Log in button comes back, and a retry supersedes the stuck attempt (cancelling its
    // token, which would free the OAuth loopback listener) so a fresh sign-in can succeed.
    [Fact]
    public async Task A_stalled_sign_in_re_enables_the_button_and_a_retry_supersedes_it()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            var vm = new LogonViewModel { ReenableDelay = TimeSpan.FromMilliseconds(50) };
            vm.ReachabilityCheck = (_, _) => Task.FromResult(true);

            // First attempt: the browser sign-in hangs until its token is cancelled (a retry supersedes it).
            var firstCancelled = false;
            vm.Authenticate = (_, ct) => Task.Run(async () =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { firstCancelled = true; throw; }
                return (AuthResult?)null;
            }, CancellationToken.None);

            var firstLogin = ((IAsyncRelayCommand)vm.LoginCommand).ExecuteAsync(null);

            // The button re-enables once the stuck attempt passes the re-enable delay.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.Busy && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
            Assert.False(vm.Busy); // re-enabled without restarting the client

            // Retry: succeeds. It supersedes the stuck first attempt (cancelling its token).
            vm.Authenticate = (_, _) => Task.FromResult<AuthResult?>(
                new AuthResult("token2", "user@example.com"));
            AlcifraApiClient? gotApi = null;
            vm.LoginSucceeded += (api, _) => gotApi = api;

            await ((IAsyncRelayCommand)vm.LoginCommand).ExecuteAsync(null);
            await firstLogin; // the superseded attempt completes gracefully (OCE swallowed)

            Assert.NotNull(gotApi);
            Assert.True(firstCancelled); // the stuck attempt's token was cancelled → loopback listener freed
        }
        finally
        {
            ServerProfileStore.PathOverride = null;
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }
}
