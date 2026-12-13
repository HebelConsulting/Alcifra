using System;
using System.Collections.Generic;
using System.Linq;

namespace Alcifra.DesktopClient.Services;

/// <summary>One action the desktop accepts on its command line, as <c>--help</c> shows it.</summary>
/// <param name="Name">The switch, with its leading dashes.</param>
/// <param name="Value">The placeholder of a value the option takes (<c>&lt;URL&gt;</c>), or null for a flag.</param>
/// <param name="Description">One sentence, in the console apps' voice.</param>
public sealed record DesktopOption(string Name, string? Value, string Description)
{
    /// <summary>The switch as help prints it.</summary>
    public string Syntax => Value is null ? Name : $"{Name} {Value}";
}

/// <summary>A titled group of <see cref="DesktopOption"/>s.</summary>
public sealed record DesktopOptionGroup(string Title, IReadOnlyList<DesktopOption> Options);

/// <summary>
/// Everything the desktop accepts on its command line, in ONE table — the source <c>--help</c> prints and the parser
/// reads its new options from (#2783's refinement, owner decision 2026-12-13).
/// </summary>
/// <remarks>
/// <para>
/// Why a table and not Spectre.Console.Cli, which <c>alcifra</c> and <c>apass</c> use (owner: "the same parser if
/// possible"): that library models a tree of COMMANDS, while the desktop is one invocation with modifier switches that
/// the manual-capture and verification scripts already use — adopting it would mean re-declaring every switch as a
/// command option (its strict parser then rejecting anything not declared) and rendering through Spectre's console,
/// which ADR 0906 forbids application code to write to. The table keeps the console apps' HELP SHAPE (grouped
/// actions, the same wording) without rewriting how the flags are consumed.
/// </para>
/// <para>
/// The switches marked internal are the headless checks the UI suites and the manual capture run. They stay listed
/// because the owner asked for ALL actions to be visible, and because hiding them is what makes people read
/// Program.cs; the section says plainly that they are unsupported.
/// </para>
/// </remarks>
public static class DesktopCommandLine
{
    // Every headless hook the client reads besides the documented ones. Kept verbatim so --help names them all.
    private static readonly string[] InternalHooks =
    [
        "--browser-host-shim",
        "--annotation-save-test", "--breadcrumb-test", "--checkin-comment-test", "--column-drag-test", "--columns-test",
        "--connlost-signout-test", "--datepicker-test", "--diff-test", "--folder-picker-test", "--hitcopy-test",
        "--icon-test", "--indexscroll-test", "--intray-collapse-test", "--intray-insert-test", "--list-scroll-test",
        "--modify-test", "--multipage-test", "--newfolder-test", "--pdf-opaque-test", "--reference-test",
        "--referencing-test", "--reftree-test", "--reset-layout-test", "--saveas-test", "--search-test",
        "--searchclear-test", "--selftest", "--shortcut-test", "--sort-thumbs-test", "--textfind-test",
        "--treerefresh-test", "--upload-test", "--workflow-test", "--zoom-test",
    ];

    /// <summary>The option table, in the order help prints it.</summary>
    public static IReadOnlyList<DesktopOptionGroup> Groups { get; } =
    [
        new("Sign-in and support", [
            new("--login", null, "Sign in from the console (device code, as alcifra/apass do) for --url, and exit."),
            new("--upload-logs", null, "Bundle this installation's log files and diagnostics and file them in the archive, then exit."),
            new("--url", "<URL>", "Base URL of the installation, e.g. https://archive.example.com. Defaults to $ALCIFRA_URL."),
            new("--folder", "<HREF>", "Where --upload-logs files the bundle (a folder's href). Defaults to your personal space."),
            new("--print-only", null, "With --upload-logs: print what would be uploaded, upload nothing."),
        ]),
        new("Diagnostics", [
            new("--help", null, "Show every action and exit without opening the window."),
            new("--version", null, "Print this build's version and exit."),
            new("--verbose", null, "Log Debug to the console (the log file always carries the full detail)."),
            new("--loglevel", "<LEVEL>", "Verbose|Debug|Information|Warning|Error, for the console and the log file."),
            new("--lang", "<CODE>", "Render this launch in the given language (the manual's figures use it)."),
        ]),
        new("Hardware tokens", [
            new("--card-test", null, "List the PKCS#11 tokens this machine can see, then exit."),
            new("--card-open-test", "<FILE>", "Open the given card's key against the real token and report, then exit."),
            new("--card-envelope-test", "<FILE>", "Open a sealed envelope with the card, outside any session, then exit."),
        ]),
        new("Screenshots and manual figures", [
            new("--screenshot", "<FILE>", "Render the workbench (with --demo: its seeded backend) to a PNG."),
            new("--live-screenshot", "<NAME>", "Capture a named live figure from the running installation."),
            new("--logon-screenshot", "<FILE>", "Render the logon window to a PNG."),
            new("--servers-screenshot", "<FILE>", "Render the server manager to a PNG."),
            new("--render-pdf", "<FILE>", "Render a PDF through the preview to a PNG."),
            new("--play-check", "<FILE>", "Check the macOS memory player against a file, then exit."),
            new("--play-window", "<FILE>", "Open the macOS player window for a file, then exit."),
            new("--demo", null, "With the screenshot hooks: render against the seeded demo backend, no server."),
            new("--dark", null, "With the screenshot hooks: the dark theme."),
            new("--narrow", null, "With the screenshot hooks: the narrow (phone-width) layout."),
            new("--fit-page", null, "With the screenshot hooks: fit the page into the preview."),
            new("--menu", null, "With the screenshot hooks: open the context menu."),
            new("--marked", null, "With the screenshot hooks: show the marked (annotated) figure."),
            new("--annotationshape-screenshot", "<FILE>", "Named manual figures (module, tool and dialog captures follow the same shape)."),
            new("--appointment-screenshot", "<FILE>", "Named manual figures."),
            new("--card-screenshot", "<FILE>", "Named manual figures."),
            new("--connlost-screenshot", "<FILE>", "Named manual figures."),
            new("--devices-screenshot", "<FILE>", "Named manual figures."),
            new("--filedialog-screenshot", "<FILE>", "Named manual figures."),
            new("--key-test-screenshot", "<FILE>", "Named manual figures."),
            new("--notification-preferences-screenshot", "<FILE>", "Named manual figures."),
            new("--seal-screenshot", "<FILE>", "Named manual figures."),
            new("--sortdialog-screenshot", "<FILE>", "Named manual figures."),
            new("--tube-screenshot", "<FILE>", "Named manual figures."),
        ]),
        new("Internal check hooks (unsupported)", InternalHooks
            .Select(name => new DesktopOption(name, name.EndsWith("-test", StringComparison.Ordinal) ? null : "<…>", "Headless verification hook — used by the UI suites and the manual capture."))
            .ToList()),
    ];

    /// <summary>Whether this launch asked for help.</summary>
    public static bool WantsHelp(string[] args) => args.Contains("--help") || args.Contains("-h");

    /// <summary>Whether this launch asked for the version.</summary>
    public static bool WantsVersion(string[] args) => args.Contains("--version");

    /// <summary>The value after <paramref name="name"/>, or null when the switch is absent or has none.</summary>
    public static string? ValueOf(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>The whole help text, one line per row, in the console apps' shape.</summary>
    public static IEnumerable<string> Help()
    {
        yield return $"{Alcifra.Localization.Strings.ProductName} desktop client — actions";
        foreach (var group in Groups)
        {
            yield return string.Empty;
            yield return group.Title + ":";
            foreach (var option in group.Options)
            {
                yield return $"  {option.Syntax,-44} {option.Description}";
            }
        }

        yield return string.Empty;
        yield return "Started with no action, the workbench opens as usual.";
    }
}
