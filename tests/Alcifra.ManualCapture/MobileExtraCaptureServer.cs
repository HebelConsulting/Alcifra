using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.SelfHosting;
using Microsoft.Extensions.Logging;

namespace Alcifra.ManualCapture;

/// <summary>
/// A disposable local Manual-shaped tenant for the mobile manual's password-store and offline-archive figures (#2927):
/// boots <see cref="SelfHostedApp"/>'s Demo seed with the Manual tenant's repository and administrator names and a
/// recovery certificate, opens certificate self-service so the emulator's own key enrols, and once a key has enrolled
/// creates My Passwords entries sealed to it and exports the repository's sealed archive. Writes the ready and done
/// files for the capture script and serves until SIGTERM/SIGINT.
/// </summary>
public static class MobileExtraCaptureServer
{
    public const string Email = "petra@manual.alcifra.dev";
    public const string Password = SelfHostedApp.AdminPassword;
    public const string DisplayName = "Petra Keller";
    public const string RepositoryName = "Kristall Holding AG";

    public static async Task RunAsync(string readyFile, string doneFile, ILogger log)
    {
        var work = Directory.CreateTempSubdirectory("alcifra-mobile-extra-").FullName;
        var recoveryPath = Path.Combine(work, "recovery.pem");
        using (var key = RSA.Create(2048))
        {
            var request = new CertificateRequest(
                "CN=Manual capture recovery", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, critical: false));
            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            await File.WriteAllTextAsync(recoveryPath, certificate.ExportCertificatePem());
        }

        var extraEnvironment = new Dictionary<string, string>
        {
            ["Demo__Administrator__Email"] = Email,
            ["Demo__Administrator__DisplayName"] = DisplayName,
            ["Demo__RepositoryName"] = RepositoryName,
            ["Demo__RecoveryCertificatePath"] = recoveryPath,
            // The same fixed instant on the phone and tablet runs, so the archive shows one dataset.
            ["Demo__Clock"] = "2026-12-18T09:41:00Z",
        };
        // The office-preview figures (core ADR 1269, mobile ADR 0079) show the phone's own quick look: a Gotenberg
        // URL nothing listens on makes the server's conversion fail, so the ladder falls to the in-app renderer.
        if (Environment.GetEnvironmentVariable("MANUAL_CAPTURE_GOTENBERG_URL") is { Length: > 0 } unavailableGotenberg)
        {
            extraEnvironment["Gotenberg__Url"] = unavailableGotenberg;
        }

        await using var app = new SelfHostedApp
        {
            Logger = log,
            StoragePublicHost = "localhost",
            ExtraEnvironment = extraEnvironment,
        };
        await app.StartAsync();
        log.LogInformation("[mobile-extra] app ready at {BaseUrl}", app.BaseUrl);

        ApiClientSettings.ApiRootUrl = app.BaseUrl;
        var token = await SelfHostedLogin.GetUserTokenAsync(app.BaseUrl, Email, Password);
        var core = new ApiCore(token);
        var repositories = await core.Http.GetFromJsonAsync<JsonElement>("/api/repositories");
        var repositoryId = repositories.GetProperty("repositories").EnumerateArray()
            .First(r => r.GetProperty("name").GetString() == RepositoryName)
            .GetProperty("id").GetGuid();
        await StrictCaptureFixture.AllowPhoneEnrolmentAsync(core, repositoryId);

        var ready = new { url = app.BaseUrl, storage = app.StorageUrl, email = Email, password = Password, repository = RepositoryName };
        await File.WriteAllTextAsync(readyFile, JsonSerializer.Serialize(ready));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(readyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        log.LogInformation("[mobile-extra] ready; waiting for the emulator's key to enrol ({File})", readyFile);
        for (var attempt = 0; ; attempt++)
        {
            using var response = await core.Http.GetAsync("/api/me/reader-certificates");
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                if (body.TryGetProperty("certificates", out var certificates) && certificates.GetArrayLength() > 0)
                {
                    break;
                }
            }

            if (attempt >= 299)
            {
                throw new TimeoutException("No reader certificate was enrolled for the capture user.");
            }

            await Task.Delay(2000);
        }

        // The password store the mobile manual's chapter shows: a folder and two entries, sealed to the enrolled key.
        var passwords = new PasswordStoreClient(core);
        var myPasswords = await passwords.EnsureMyPasswordsAsync();
        if (!myPasswords.CanCreateEntries)
        {
            throw new InvalidOperationException("My Passwords offers no new entries — the enrolled certificate could not be read.");
        }

        await passwords.CreateFolderAsync(myPasswords, "Work");
        await passwords.CreateEntryAsync(myPasswords, "GitHub", new PasswordEntryContent("Cedar-Pine-2026!", [
            new PasswordEntryField(PasswordEntryFieldNames.Url, "https://github.example"),
            new PasswordEntryField(PasswordEntryFieldNames.UserName, "alice"),
            new PasswordEntryField(PasswordEntryFieldNames.Notes, "Personal account."),
        ]));
        await passwords.CreateEntryAsync(myPasswords, "GitHub (bob)", new PasswordEntryContent("River-Stone-2026!", [
            new PasswordEntryField(PasswordEntryFieldNames.Url, "https://github.example/bob"),
            new PasswordEntryField(PasswordEntryFieldNames.UserName, "bob"),
        ]));

        // The sealed offline archive of the repository the manual's archive chapter opens.
        var archivePath = Path.Combine(work, "capture.alcifra");
        using (var response = await core.Http.GetAsync($"/api/documents/{repositoryId}/offline-archive"))
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"the offline archive export failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            }

            await File.WriteAllBytesAsync(archivePath, await response.Content.ReadAsByteArrayAsync());
        }

        await File.WriteAllTextAsync(doneFile, JsonSerializer.Serialize(new { archive = archivePath }));
        log.LogInformation("[mobile-extra] entries and archive ready ({Archive})", archivePath);

        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.TrySetResult();
        });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            context.Cancel = true;
            stop.TrySetResult();
        });
        await stop.Task;
    }
}
