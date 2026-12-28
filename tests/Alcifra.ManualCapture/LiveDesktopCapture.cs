using System.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using Alcifra.SelfHosting;

namespace Alcifra.ManualCapture;

// Captures the desktop screens classified Capture.Live against the REAL seeded app (#1358) — the same
// SelfHostedApp engine the web capture already boots, so on `main` this is incremental cost rather than new
// cost: Docker is up for the web shots anyway. Chrome is NOT needed; the desktop client renders headlessly.
//
// WHY THIS EXISTS. The published desktop figures came from a hand-written fixture while the web figures were
// driven live, so one manual described two datasets — and a fixture cannot fail when the product moves, which
// makes the drift silent by construction. The fixture path stays in DesktopCapture as the PR gate's
// Docker-free render smoke; this is what the published manual uses.
public static class LiveDesktopCapture
{
    public static async Task RunAsync(string outDir, ILogger log, string lang = "en", string? only = null)
    {
        var live = Screens.Desktop.Where(s => s.Capture == Capture.Live && (only is null || s.Name == only)).ToList();
        if (live.Count == 0)
        {
            log.LogInformation("[desktop-live] no screens are classified Capture.Live — nothing to do.");
            return;
        }

        var repoRoot = Paths.RepoRoot();
        var desktopCsproj = Path.Combine(repoRoot, "src", "Alcifra.DesktopClient", "Alcifra.DesktopClient.csproj");

        // The vendor key the staged TestModule verifies its licence with (#2590): generated per run, its private half
        // signing the strict capture tenant's licence — the same pair the desktop strict tests use.
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        // The same frozen clock the web capture uses (ADR 0510). Byte-determinism is the property that makes a
        // regenerated manual's diff readable, and two capture paths against two clocks could not share a manual.
        await using var app = new SelfHostedApp
        {
            DemoClock = "2026-06-01T09:00:00Z",
            WithOcrSidecar = true,
            Logger = log,
            // The strict capture tenant (#2590): a capture-only strict tenant, the staged TestModule answering its
            // reader certificates, and the bootstrapped platform administrator that provisions it.
            StrictTenantName = StrictCaptureFixture.TenantName,
            PlatformAdminClientId = StrictCaptureFixture.PlatformAdminClientId,
            PlatformAdminClientSecret = StrictCaptureFixture.PlatformAdminClientSecret,
            TestModuleVerifyKeyPem = vendorKey.ExportSubjectPublicKeyInfoPem(),
            // The sealed-audience figures (#2314) enrol invented, unattested certificates; the demo tenant admits
            // them only when this is set, which no other deployment of the seed does. The office-preview figure
            // (ADR 1269) needs the server's converter unavailable so the desktop ladder falls to quick look: a URL
            // nothing listens on fails the conversion without touching a single other live screen.
            ExtraEnvironment = new Dictionary<string, string>
            {
                ["Demo__Certificates__UnattestedAllowed"] = "true",
                ["Gotenberg__Url"] = "http://127.0.0.1:1",
            },
        };
        await app.StartAsync();
        log.LogInformation("[desktop-live] app ready at {BaseUrl}", app.BaseUrl);

        var token = await SelfHostedLogin.GetUserTokenAsync(app.BaseUrl);
        // Before any screen is rendered: the sealed document and the invented keys its two figures show (#2314).
        await SealedAudienceFixture.EnsureAsync(app.BaseUrl, token, log);
        // And the strict capture tenant, its invented reader key and the document the sealed-flow figures show (#2590).
        var strict = await StrictCaptureFixture.EnsureAsync(app.BaseUrl, vendorKey, log);
        try
        {
            foreach (var screen in live)
            {
                var outPath = Path.Combine(outDir, $"desktop-{screen.Name}.png");
                log.LogInformation("[desktop-live] {Screen} → {File}", screen.Name, Path.GetFileName(outPath));

                var (screenToken, environment) = screen.Account == CaptureAccount.StrictCapture
                    ? (strict.AdminToken, screen.ReaderKey switch
                    {
                        CaptureReaderKey.Reader => new Dictionary<string, string>
                        {
                            [StrictCaptureFixture.KeyFileEnvironmentVariable] = strict.KeyFilePath,
                        },
                        CaptureReaderKey.None => new Dictionary<string, string>
                        {
                            [StrictCaptureFixture.NoSoftwareKeysEnvironmentVariable] = "1",
                        },
                        _ => new Dictionary<string, string>(),
                    })
                    : (token, new Dictionary<string, string>());

                // TWICE, and the second one into a scratch file: a live capture has ordering and timing surfaces a
                // fixture does not, and a figure that differs run to run makes every regenerated-manual commit
                // unreadable — so nondeterminism FAILS here rather than churning on main forever (owner-decided).
                await CaptureAsync(repoRoot, desktopCsproj, outPath, app.BaseUrl, screenToken, screen.Name, lang, environment);
                var second = Path.Combine(Path.GetTempPath(), $"manual-determinism-{screen.Name}-{Guid.NewGuid():N}.png");
                try
                {
                    await CaptureAsync(repoRoot, desktopCsproj, second, app.BaseUrl, screenToken, screen.Name, lang, environment);
                    if (!Same(outPath, second))
                    {
                        throw new InvalidOperationException(
                            $"The live capture of '{screen.Name}' is NOT deterministic: two runs against the same "
                            + "app produced different bytes. Find what moves — an ordering that is not pinned, a "
                            + "relative timestamp, a value the frozen clock does not reach — rather than accepting "
                            + "a figure that changes on every main run. Until it is fixed, classify the screen "
                            + "Capture.Fixture with that as its reason.");
                    }
                }
                finally
                {
                    File.Delete(second);
                }
            }
        }
        finally
        {
            StrictCaptureFixture.Cleanup(strict);
        }
    }

    private static bool Same(string a, string b)
    {
        using var left = File.OpenRead(a);
        using var right = File.OpenRead(b);
        return SHA256.HashData(left).AsSpan().SequenceEqual(SHA256.HashData(right));
    }

    private static async Task CaptureAsync(
        string repoRoot, string csproj, string outPath, string baseUrl, string token, string name, string lang,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (File.Exists(outPath))
        {
            File.Delete(outPath);
        }

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        // The capture-only reader key is passed through the environment, never argv (so it cannot appear on a
        // logged command line) and never inherited accidentally from the harness's own environment.
        psi.Environment.Remove(StrictCaptureFixture.KeyFileEnvironmentVariable);
        psi.Environment.Remove(StrictCaptureFixture.NoSoftwareKeysEnvironmentVariable);
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            psi.Environment[key] = value;
        }

        // --framework is required since the desktop client multi-targeted (ADR 0831); net10.0 is always right
        // here, because the capture harness runs on Linux and macOS.
        foreach (var a in new[]
                 {
                     "run", "--project", csproj, "--framework", "net10.0", "--no-build", "--no-launch-profile",
                     "--", "--live-screenshot", outPath, baseUrl, token, name, "--lang", lang,
                 })
        {
            psi.ArgumentList.Add(a);
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start the desktop client.");
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Live capture '{name}' exited {proc.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        }

        // A capture that writes nothing and says nothing is how a stale figure ships — the same lesson the
        // fixture path records.
        if (!File.Exists(outPath))
        {
            throw new InvalidOperationException(
                $"Live capture '{name}' produced no file ({outPath}), though the client exited 0.\nSTDOUT:\n{stdout}");
        }
    }
}
