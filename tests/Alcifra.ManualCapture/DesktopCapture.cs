using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Alcifra.ManualCapture;

// Captures the desktop (Avalonia) screens by shelling out to the client's own headless --screenshot hooks
// (DesktopClient/Program.cs) — one subprocess per screen. Fully self-contained: the hooks render in-process demo
// data via Avalonia.Headless + Skia, so there is no backend/Docker/Chrome dependency. Cheap enough to run as the PR
// gate (ADR 0502).
public static class DesktopCapture
{
    public static async Task RunAsync(string outDir, ILogger log, string lang = "en", string? only = null)
    {
        var repoRoot = Paths.RepoRoot();
        var desktopCsproj = Path.Combine(repoRoot, "src", "Alcifra.DesktopClient", "Alcifra.DesktopClient.csproj");

        foreach (var screen in Screens.Desktop.Where(s => only is null || s.Name == only))
        {
            var outPath = Path.Combine(outDir, $"desktop-{screen.Name}.png");
            if (File.Exists(outPath))
            {
                File.Delete(outPath);
            }

            string[] pdfArg = screen.Pdf is { } rel ? ["--pdf", Path.Combine(repoRoot, rel)] : [];
            string[] quickLookArg = screen.QuickLook is { } quickLook ? ["--quicklook", Path.Combine(repoRoot, quickLook)] : [];
            var appArgs = screen.Window switch
            {
                DesktopWindow.Logon => new[] { "--logon-screenshot", outPath },
                DesktopWindow.Servers => ["--servers-screenshot", outPath],
                DesktopWindow.SortDialog => ["--sortdialog-screenshot", outPath, Path.Combine(repoRoot, screen.Pdf!)],
                DesktopWindow.ContactDialog => ["--contact-screenshot", outPath, "--raw"],
                DesktopWindow.BookingDialog => ["--booking-screenshot", outPath],
                // The sealed document's two dialogs (#2314): their own hooks' sample data, filled so the POPULATED
                // layout is checked. Their live twins overwrite these on main (Capture.Live in Screens.cs).
                DesktopWindow.AudienceDialog => ["--audience-screenshot", outPath, "--rows"],
                DesktopWindow.SealDialog => ["--seal-screenshot", outPath],
                DesktopWindow.CardPin => ["--card-screenshot", outPath, "--pin", "--rows"],
                DesktopWindow.DeviceDialog => ["--device-screenshot", outPath, "--files-locked"],
                _ => ["--screenshot", outPath, "--demo", .. screen.Flags, .. pdfArg, .. quickLookArg],
            };

            log.LogInformation("[desktop] {Screen} → {File}", screen.Name, Path.GetFileName(outPath));
            // The client renders every hook in --lang's language (its Program.cs, ADR 1011).
            await RunDesktopAsync(repoRoot, desktopCsproj, [.. appArgs, "--lang", lang]);

            if (!File.Exists(outPath))
            {
                throw new InvalidOperationException(
                    $"Desktop capture '{screen.Name}' produced no file ({outPath}). A screen may have been renamed/removed — update Screens.cs and the desktop --screenshot hooks.");
            }
        }
    }

    private static async Task RunDesktopAsync(string repoRoot, string csproj, string[] appArgs)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // --framework is REQUIRED since the desktop client multi-targeted (#1398, ADR 0831): `dotnet run`
        // refuses outright on a multi-target project, and every figure in the manual comes through here. The
        // capture harness runs on Linux and macOS, so net10.0 is always the right one — the Windows TFM exists
        // for the PKCS#11 ABI, not for rendering.
        foreach (var a in new[] { "run", "--project", csproj, "--framework", "net10.0", "--no-build", "--no-launch-profile", "--" })
        {
            psi.ArgumentList.Add(a);
        }

        foreach (var a in appArgs)
        {
            psi.ArgumentList.Add(a);
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start the desktop client.");
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Desktop client exited {proc.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        }
    }
}
