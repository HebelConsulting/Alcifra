using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Alcifra.SelfHosting;
using Microsoft.Extensions.Logging;

namespace Alcifra.ManualCapture;

/// <summary>
/// The local strict stack the phone manual's figures are captured against (#2590): boots the real self-hosted app
/// with a disposable strict tenant whose certificate settings admit the emulator's own keystore key, provisions the
/// tenant through <see cref="StrictCaptureFixture.EnsurePhoneAsync"/>, writes the connection details for the capture
/// script, and serves until the script stops it.
/// </summary>
public static class StrictPhoneCaptureServer
{
    /// <summary>Runs until SIGTERM/SIGINT, keeping the self-hosted app alive for the emulator walk.</summary>
    public static async Task RunAsync(string readyFile, ILogger log)
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using var app = new SelfHostedApp
        {
            Logger = log,
            StrictTenantName = StrictCaptureFixture.TenantName,
            PlatformAdminClientId = StrictCaptureFixture.PlatformAdminClientId,
            PlatformAdminClientSecret = StrictCaptureFixture.PlatformAdminClientSecret,
            TestModuleVerifyKeyPem = vendorKey.ExportSubjectPublicKeyInfoPem(),
            ExtraEnvironment = new Dictionary<string, string>
            {
                // A module that licenses enrolment switches the reader answer to the core registry (ADR 0935), which
                // is where a phone's self-service enrollment files its own key.
                ["ALCIFRA_TESTMODULE_LICENSES_ENROLMENT"] = "1",
            },
        };
        await app.StartAsync();
        log.LogInformation("[strict-phone] app ready at {BaseUrl}", app.BaseUrl);

        var setup = await StrictCaptureFixture.EnsurePhoneAsync(app.BaseUrl, vendorKey, log);
        var ready = new
        {
            url = app.BaseUrl,
            email = setup.AdminEmail,
            password = setup.AdminPassword,
            repository = StrictCaptureFixture.RepositoryName,
            folder = StrictCaptureFixture.PhoneFolderName,
            document = StrictCaptureFixture.DocumentName,
        };
        await File.WriteAllTextAsync(readyFile, JsonSerializer.Serialize(ready));
        if (!OperatingSystem.IsWindows())
        {
            // The file carries the throwaway tenant administrator's password; only the capture process may read it.
            File.SetUnixFileMode(readyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        log.LogInformation("[strict-phone] ready; waiting for the phone capture to finish ({File})", readyFile);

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
