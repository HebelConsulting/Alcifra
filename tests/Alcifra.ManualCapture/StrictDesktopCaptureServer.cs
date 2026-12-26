using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Alcifra.SelfHosting;
using Microsoft.Extensions.Logging;

namespace Alcifra.ManualCapture;

/// <summary>
/// The local strict stack the desktop strict film is captured against (#2590, ADR 1207): boots the real self-hosted
/// app with the disposable strict capture tenant, provisions it through <see cref="StrictCaptureFixture.EnsureAsync"/>,
/// writes the connection details for the video-walk capture script, and serves until the script stops it.
/// </summary>
public static class StrictDesktopCaptureServer
{
    /// <summary>Runs until SIGTERM/SIGINT, keeping the self-hosted app alive for the film capture.</summary>
    public static async Task RunAsync(string readyFile, ILogger log)
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using var app = new SelfHostedApp
        {
            // The same frozen clock the live desktop figures use (ADR 0510) — the film shows the same tenant, and a
            // frame sequence captured twice must agree.
            DemoClock = "2026-06-01T09:00:00Z",
            WithOcrSidecar = true,
            Logger = log,
            StrictTenantName = StrictCaptureFixture.TenantName,
            PlatformAdminClientId = StrictCaptureFixture.PlatformAdminClientId,
            PlatformAdminClientSecret = StrictCaptureFixture.PlatformAdminClientSecret,
            TestModuleVerifyKeyPem = vendorKey.ExportSubjectPublicKeyInfoPem(),
        };
        await app.StartAsync();
        log.LogInformation("[strict-desktop] app ready at {BaseUrl}", app.BaseUrl);

        var setup = await StrictCaptureFixture.EnsureAsync(app.BaseUrl, vendorKey, log);
        try
        {
            var ready = new
            {
                url = app.BaseUrl,
                token = setup.AdminToken,
                keyFile = setup.KeyFilePath,
                repository = StrictCaptureFixture.RepositoryName,
                document = StrictCaptureFixture.DocumentName,
                entry = StrictCaptureFixture.PasswordEntryName,
            };
            await File.WriteAllTextAsync(readyFile, JsonSerializer.Serialize(ready));
            if (!OperatingSystem.IsWindows())
            {
                // The file carries the throwaway tenant administrator's token and the reader key's path; only the
                // capture process may read it.
                File.SetUnixFileMode(readyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            log.LogInformation("[strict-desktop] ready; waiting for the film capture to finish ({File})", readyFile);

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
        finally
        {
            StrictCaptureFixture.Cleanup(setup);
        }
    }
}
