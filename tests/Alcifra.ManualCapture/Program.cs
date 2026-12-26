using Microsoft.Extensions.Logging;
using Alcifra.ConsoleLogging;
using Alcifra.ManualCapture;

// The user-manual screenshot-capture harness (ADR 0502). Emits a deterministic set of PNGs the Typst manual
// references by stable name, so the manual is always in step with the real UI.
//
//   dotnet run --project tests/Alcifra.ManualCapture -- [--desktop] [--web] [--out <dir>]
//
//   --desktop        capture the Avalonia desktop screens from the FIXTURE (cheap, self-contained — the PR gate)
//   --desktop-live    capture the desktop screens classified Capture.Live against the real seeded app (#1358;
//                     Testcontainers, no Chrome; main only). What the PUBLISHED manual uses for those screens.
//   --web            capture the Blazor web screens (heavy — Testcontainers + Chrome; main only)
//   (neither)   capture both
//   --out <dir> output directory (default: manual/screenshots, or manual/screenshots/<lang> for another language)
//   --lang <code>  the app's language: en (default) or de, for the German manual's figures (ADR 1011)
//   --only <name>  capture just one screen (e.g. --only strict-passwords), for iterating on a figure
//   --variant <id> the brand's palette variant to capture in (#2319), for that variant's manual
//   --serve-strict-phone <file>  boot the local strict stack for the phone manual's figures (#2590), write its
//                     connection details to <file>, and serve until SIGTERM/SIGINT
//   --serve-strict-desktop <file>  boot the local strict stack for the desktop strict film (#2590), write its
//                     connection details to <file>, and serve until SIGTERM/SIGINT
//   --serve-mobile-extra <ready> <done>  boot the disposable Manual-shaped tenant for the mobile manual's password
//                     and offline-archive figures (#2927), writing its connection details and then the archive
//
// Its progress goes through the shared plain logger to stderr (ADRs 0906/0911); it has no data output — the
// result is the PNGs. The factory is disposed before exit so the console logger's background writer flushes.

using var logging = PlainConsoleLogging.CreateFactory();
var log = logging.CreateLogger("manual-capture");

// Unknown or incomplete flags are a usage error (#2929): silently falling through to "capture both" ran a full
// default capture when a typo or a renamed flag was given, overwriting the committed figures.
var usageError = ValidateArgs(args);
if (usageError is not null)
{
    log.LogError("[manual-capture] {Error}", usageError);
    return Alcifra.ExitCodes.Usage;
}

var servePhoneIndex = Array.IndexOf(args, "--serve-strict-phone");
if (servePhoneIndex >= 0)
{
    if (servePhoneIndex + 1 >= args.Length)
    {
        throw new ArgumentException("--serve-strict-phone needs the ready-file path.");
    }

    await StrictPhoneCaptureServer.RunAsync(args[servePhoneIndex + 1], log);
    return Alcifra.ExitCodes.Success;
}

var serveDesktopIndex = Array.IndexOf(args, "--serve-strict-desktop");
if (serveDesktopIndex >= 0)
{
    if (serveDesktopIndex + 1 >= args.Length)
    {
        throw new ArgumentException("--serve-strict-desktop needs the ready-file path.");
    }

    await StrictDesktopCaptureServer.RunAsync(args[serveDesktopIndex + 1], log);
    return Alcifra.ExitCodes.Success;
}

var mobileExtraIndex = Array.IndexOf(args, "--serve-mobile-extra");
if (mobileExtraIndex >= 0)
{
    if (mobileExtraIndex + 2 >= args.Length)
    {
        throw new ArgumentException("--serve-mobile-extra needs the ready-file and done-file paths.");
    }

    await MobileExtraCaptureServer.RunAsync(args[mobileExtraIndex + 1], args[mobileExtraIndex + 2], log);
    return Alcifra.ExitCodes.Success;
}

var desktopLive = args.Contains("--desktop-live");
// `--desktop` is a prefix of `--desktop-live`, so ask for the exact flag: Contains on the array is an exact
// match per element, but reading it as "the desktop path" when only --desktop-live was given would run the
// fixture capture too and OVERWRITE the live figure with the fixture one — silently, and in that order.
var desktop = args.Contains("--desktop");
var web = args.Contains("--web");
if (!desktop && !web && !desktopLive)
{
    desktop = web = true;
}

var langIndex = Array.IndexOf(args, "--lang");
var lang = langIndex >= 0 && langIndex + 1 < args.Length ? args[langIndex + 1] : "en";
// The harness looks up the labels it clicks in the app's strings, in the language it captures.
Alcifra.Localization.Culture.Apply(lang);

// A palette variant (#2319): set for this process, so the self-hosted API serves it and the desktop it starts wears it.
var variantIndex = Array.IndexOf(args, "--variant");
if (variantIndex >= 0 && variantIndex + 1 < args.Length)
{
    Environment.SetEnvironmentVariable("Branding__Variant", args[variantIndex + 1]);
}

// A single screen name, for iterating on one figure without running the whole live half (#2590).
var onlyIndex = Array.IndexOf(args, "--only");
var only = onlyIndex >= 0 && onlyIndex + 1 < args.Length ? args[onlyIndex + 1] : null;

var outIndex = Array.IndexOf(args, "--out");
var outDir = outIndex >= 0 && outIndex + 1 < args.Length
    ? Path.GetFullPath(args[outIndex + 1])
    : lang == "en"
        ? Path.Combine(Paths.RepoRoot(), "manual", "screenshots")
        : Path.Combine(Paths.RepoRoot(), "manual", "screenshots", lang);
Directory.CreateDirectory(outDir);
log.LogInformation("[manual-capture] {Lang} output → {OutDir}", lang, outDir);

if (desktop)
{
    await DesktopCapture.RunAsync(outDir, log, lang, only);
}

// AFTER the fixture pass, deliberately: where both run, the live figure is the one that must survive, and the
// published manual's screens are the live ones.
if (desktopLive)
{
    await LiveDesktopCapture.RunAsync(outDir, log, lang, only);
}

if (web)
{
    await WebCapture.RunAsync(outDir, log, lang, only);
}

log.LogInformation("[manual-capture] done.");
return Alcifra.ExitCodes.Success;

static string? ValidateArgs(string[] args)
{
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--desktop":
            case "--desktop-live":
            case "--web":
                break;
            case "--out":
            case "--lang":
            case "--only":
            case "--variant":
            case "--serve-strict-phone":
            case "--serve-strict-desktop":
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return $"{args[i]} needs a value.";
                }

                i++;
                break;
            case "--serve-mobile-extra":
                if (i + 2 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || args[i + 2].StartsWith("--", StringComparison.Ordinal))
                {
                    return "--serve-mobile-extra needs the ready-file and done-file paths.";
                }

                i += 2;
                break;
            default:
                return $"unknown argument '{args[i]}'. Known flags: --desktop, --desktop-live, --web, --out, --lang, --only, --variant, --serve-strict-phone, --serve-strict-desktop, --serve-mobile-extra.";
        }
    }

    return null;
}
