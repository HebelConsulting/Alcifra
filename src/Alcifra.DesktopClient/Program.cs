using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.LogicalTree;
using Projektanker.Icons.Avalonia;
using Projektanker.Icons.Avalonia.MaterialDesign;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.DesktopClient.Views;
using Alcifra.ApiClient;

namespace Alcifra.DesktopClient;

internal static class Program
{
    // ATTACH_PARENT_PROCESS — attach to the console of whatever launched us, if there is one.
    private const uint AttachParentProcess = 0xFFFFFFFF;

    // DllImport rather than the newer LibraryImport: the latter's source generator emits unsafe code, which
    // would mean turning on AllowUnsafeBlocks for the whole project to gain nothing — this is one call with a
    // blittable argument and a bool return, which the classic marshaller handles without any of that.
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint dwProcessId);

    [STAThread]
    public static void Main(string[] args)
    {
        // The app is a WINDOWS subsystem binary (#421), so Windows gives it no console — which is the point: a
        // console window that owns the GUI process kills the session when a user tidies it away. The cost is
        // that the headless verification hooks (--screenshot, --selftest, --render-pdf, the VM-check flags)
        // would print into nowhere when run from a terminal. So when there ARE arguments, we attach to the
        // launching console first.
        //
        // Any argument means a diagnostic run: a normal launch — Explorer, the taskbar, a shortcut — passes
        // none. That is a more durable test than listing the flags, which would silently rot as flags are added.
        // It must happen before ANY console use, because .NET binds the console streams lazily on first touch.
        // Nothing to do on macOS/Linux, where the process already has whatever stdout it was given.
        //
        // Attaching borrows the LAUNCHING console (it never creates a window — #421 forbids OWNING one), so it is
        // tried on every launch, not only a diagnostic one: a support conversation starts the app from a terminal and
        // expects to be told where the log is (owner decision 2026-12-13).
        if (OperatingSystem.IsWindows())
        {
            AttachConsole(AttachParentProcess); // false simply means there was no parent console — nothing to do
        }

        // The log comes up before anything that might want to write to it (ADR 0613). --loglevel sets BOTH sinks
        // for this run (the file's default stays Verbose: it is what a support conversation reads); --verbose lifts
        // only the console, to Debug.
        var levelArgument = Services.DesktopCommandLine.ValueOf(args, "--loglevel");
        var level = levelArgument is not null
            && Enum.TryParse<Serilog.Events.LogEventLevel>(levelArgument, ignoreCase: true, out var parsed)
            && parsed is not Serilog.Events.LogEventLevel.Fatal
                ? parsed
                : (Serilog.Events.LogEventLevel?)null;
        Services.DesktopLog.Initialize(verbose: args.Contains("--verbose"), level: level);

        // --help and --version answer on the console and leave WITHOUT a window; nothing is migrated for them.
        if (Services.DesktopCommandLine.WantsHelp(args))
        {
            foreach (var line in Services.DesktopCommandLine.Help())
            {
                Services.DesktopLog.Info("{Line}", line);
            }

            return;
        }

        if (Services.DesktopCommandLine.WantsVersion(args))
        {
            Services.DesktopLog.Info("{Version}", typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown");
            return;
        }

        // The settings folder has just been moved to the brand's name by DesktopPaths (the log call above was the
        // first to touch it); the secrets still live under the old keychain service until they are moved across.
        Services.TokenSessions.MigrateLegacySecrets();

        // …and an autofill host registered before the move still names the old launcher: repoint it once.
        Services.DesktopHostMigration.Repoint();

        // The console actions the desktop shares with the tools (#2783's refinement): sign in for the workbench, or
        // file this installation's logs. Headless — the window never opens — and their own exit code is the process's.
        if (Services.DesktopSupportCommands.Wants(args))
        {
            Environment.ExitCode = Services.DesktopSupportCommands.RunAsync(args, CancellationToken.None).GetAwaiter().GetResult();
            return;
        }

        // Copies staged for native open by earlier runs do not outlive them (#2785, ADR 1212).
        Services.NativeFileOpener.SweepAllTemps();

        // The support line (owner decision 2026-12-13): where the log is, this build, and the server last used — one
        // line a person can paste into a mail. It goes through the log (ADR 0906), so it prints exactly when a
        // console was attached and lands in the file either way.
        Services.DesktopLog.Info("Logs: {LogFile} | {ProductName} {Version} | profile: {Profile}",
            Path.Combine(Services.DesktopLog.Directory, $"alcifra-{DateTime.Now:yyyyMMdd}.log"),
            Alcifra.Localization.Strings.ProductName,
            typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown",
            Services.ServerProfileStore.LastSelectedProfile(Services.ServerProfileStore.Load())?.Name ?? "none");

        // The headless hooks report through the log (ADR 0906) and leave by `return` or Environment.Exit; both
        // raise ProcessExit, so this one handler flushes the sinks on every way out — and sweeps the staged copies
        // of this session (#2785, ADR 1212).
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Services.NativeFileOpener.SweepTemp();
            Services.DesktopLog.Shutdown();
        };

        // `--lang <code>` renders every headless hook in that language, as the logon window's choice does for a
        // session: the manual's German figures are captured this way (ADR 1011). Several hooks read the same flag
        // themselves; applying it here first covers the ones that do not (--screenshot).
        var langIndex = Array.IndexOf(args, "--lang");
        if (langIndex >= 0 && langIndex + 1 < args.Length)
        {
            Alcifra.Localization.Culture.Apply(args[langIndex + 1]);
        }

        // An alcifra:// launch (#761): the OS hands the link as an argument. Parked on the view-model and
        // consumed once the user is signed in and the workbench is loaded — a deep link cannot skip login.
        if (args.FirstOrDefault(Alcifra.ApiClient.DeepLinks.IsSchemeLink) is { } schemeLink)
        {
            Services.DesktopLog.Debug("Deep link: launched with {Link}", schemeLink);
            ViewModels.MainWindowViewModel.PendingDeepLink = schemeLink;
        }

        // Registering the scheme is idempotent per-user work on Windows (HKCU needs no elevation); macOS reads
        // it from the app bundle's Info.plist and Linux from the packaged .desktop file, both set at packaging.
        Services.WindowsSchemeRegistration.EnsureRegistered();

        // Crash guard (ADR "Desktop crash guard"): surface unhandled background/unobserved exceptions in the
        // "lost connection" modal instead of taking the app down. UI-thread async-void handlers are guarded
        // separately via Safe.Fire.
        //
        // The dialog tells the user; the log keeps the DETAIL. Before this, the exception died with the dialog —
        // so "it crashed and I clicked OK" was the entire available evidence.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                Services.DesktopLog.Fatal(ex, "Unhandled exception on {Thread}", Environment.CurrentManagedThreadId);
                Services.DesktopLog.Shutdown(); // hard-crash exception (ADR 1227): disposing flushes the async sinks before the process goes down
                Services.AppExceptions.Report(ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Services.DesktopLog.Error(e.Exception, "Unobserved task exception");
            Services.AppExceptions.Report(e.Exception);
            e.SetObserved();
        };

        // Register the Material Design Icons provider (backs the <i:Icon Value="mdi-…" /> glyphs).
        IconProvider.Current.Register<MaterialDesignIconProvider>();

        // The headless hooks live in HeadlessHooks since the file reached the 1000-line ceiling (#2783's refinement):
        // a hook that ran has already exited; none matching falls through to the window.
        if (HeadlessHooks.Run(args) is { } hookExit)
        {
            Environment.ExitCode = hookExit;
            return;
        }

        // A double-clicked .alcifra arrives as an ARGUMENT (owner 2026-12-03); App opens it once the logon window exists.
        Services.ArchiveLaunch.TakeLaunchArguments(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Referenced by the Avalonia design-time tooling too.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithBrandFont()
            .LogToTrace();



}
