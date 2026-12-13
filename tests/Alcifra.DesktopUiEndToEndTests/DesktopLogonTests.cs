using CommunityToolkit.Mvvm.Input;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.UiEndToEndTests;

// The startup logon window VM (ADR "Desktop logon window", login redesign slice B) — pure logic, no server or
// browser (the reachability + OAuth steps are injectable seams): auto-seed a default server, show the "no
// connection" message when the server is unreachable, and fire LoginSucceeded + remember the choices on success.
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

            // Auto-seeded the public Demo deployment (the default) plus a Local one; English selected (issue #269).
            Assert.Equal(2, vm.Servers.Count);
            Assert.Equal(LogonViewModel.DemoServerName, vm.Servers[0].Name); // the brand's demo domain (ADR 0994)
            Assert.Equal(LogonViewModel.DemoServerUrl, vm.Servers[0].ApiRootUrl);
            Assert.Equal("Local", vm.Servers[1].Name);
            Assert.NotNull(vm.SelectedServer);
            Assert.Equal(LogonViewModel.DemoServerName, vm.SelectedServer!.Name); // Demo is the first-run default
            Assert.Equal("en", vm.SelectedLanguage!.Code);

            // Server unreachable → the "No connection" message, and no login.
            var fired = false;
            vm.LoginSucceeded += (_, _) => fired = true;
            vm.ReachabilityCheck = (_, _) => Task.FromResult(false);
            await ((IAsyncRelayCommand)vm.LoginCommand).ExecuteAsync(null);
            Assert.Contains("No connection", vm.Status);
            Assert.False(fired);
            Assert.False(vm.Busy);

            // Reachable + a token → LoginSucceeded fires with the api client + email; the choices persist.
            vm.SelectedServer = vm.Servers.First(t => t.Name == "Local");
            vm.Username = "user@example.com";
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
            Assert.Equal("user@example.com", passedHint); // the username flows through as the login_hint

            var cfg = ServerProfileStore.Load();
            Assert.Equal("Local", cfg.LastServer);
            Assert.Equal("user@example.com", cfg.LastUsername);
            Assert.Equal("de", cfg.LastLanguage);

            // A fresh VM restores the remembered choices.
            var reopened = new LogonViewModel();
            Assert.Equal("user@example.com", reopened.Username);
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

    // The username belongs to the PROFILE (the phone's model, AlcifraMobile's profiles carry the same): choosing
    // a profile presets its own account, and switching alone saves NOTHING — a value typed and then abandoned
    // belongs to no profile.
    [Fact]
    public void Switching_a_server_presets_its_own_username_and_saves_nothing()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            ServerProfileStore.Save(new ServerConfig
            {
                Servers =
                [
                    new ServerProfile { Name = "Anna", ApiRootUrl = "https://anna.example", Username = "anna@example.com" },
                    new ServerProfile { Name = "Tom", ApiRootUrl = "https://tom.example", Username = "tom@example.com" },
                ],
                LastServer = "Anna",
            });

            var vm = new LogonViewModel();
            Assert.Equal("anna@example.com", vm.Username); // the remembered profile presets its own account

            vm.SelectedServer = vm.Servers.First(t => t.Name == "Tom");
            Assert.Equal("tom@example.com", vm.Username);

            // Switching presets only: an edited field that never signed in is not written anywhere.
            vm.Username = "typed-but-abandoned@example.com";
            vm.SelectedServer = vm.Servers.First(t => t.Name == "Anna");
            Assert.Equal("anna@example.com", vm.Username);

            var stored = ServerProfileStore.Load();
            Assert.Equal("anna@example.com", stored.Servers.First(t => t.Name == "Anna").Username);
            Assert.Equal("tom@example.com", stored.Servers.First(t => t.Name == "Tom").Username);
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

    // A successful sign-in stores the account that ACTUALLY signed in on that profile — the phone's rule: the id
    // token's email is canonical where the field held an alias. A fresh VM then presets it.
    [Fact]
    public async Task A_successful_sign_in_stores_the_resolved_email_on_its_profile()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            ServerProfileStore.Save(new ServerConfig
            {
                Servers = [new ServerProfile { Name = "Local", ApiRootUrl = "http://localhost:8080" }],
                LastServer = "Local",
            });

            var vm = new LogonViewModel();
            Assert.Equal("", vm.Username); // no account on the profile yet: presets nothing
            vm.Username = "alias";
            vm.ReachabilityCheck = (_, _) => Task.FromResult(true);
            vm.Authenticate = (_, _) => Task.FromResult<AuthResult?>(new AuthResult("token", "canonical@example.com"));
            await ((IAsyncRelayCommand)vm.LoginCommand).ExecuteAsync(null);

            // The alias in the field resolves to the account, and THAT is what the profile keeps.
            var stored = ServerProfileStore.Load();
            Assert.Equal("canonical@example.com", stored.Servers.First(t => t.Name == "Local").Username);

            var reopened = new LogonViewModel();
            Assert.Equal("canonical@example.com", reopened.Username);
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

    // Compatibility: before profiles carried an account there was one global LastUsername. It seeds the
    // last-used profile ONCE (the first time this version runs), so an upgrade keeps the remembered account.
    [Fact]
    public void The_legacy_global_username_seeds_the_last_used_profile()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logon-{Guid.NewGuid():N}.json");
        ServerProfileStore.PathOverride = tmp;
        DesktopClientOptions.ApiBaseUrl = "http://localhost:8080";
        try
        {
            ServerProfileStore.Save(new ServerConfig
            {
                Servers = [new ServerProfile { Name = "Local", ApiRootUrl = "http://localhost:8080" }],
                LastServer = "Local",
                LastUsername = "legacy@example.com",
            });

            var vm = new LogonViewModel();
            Assert.Equal("legacy@example.com", vm.Username);
            Assert.Equal("legacy@example.com", ServerProfileStore.Load().Servers.First(t => t.Name == "Local").Username);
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
