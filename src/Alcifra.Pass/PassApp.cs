using Alcifra.ApiClient.PasswordStore;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.BrowserHost;
using Alcifra.ApiClient.Login;
using Alcifra.ConsoleLogging;
using Alcifra.HardwareKeys;
using Alcifra.Pass.Commands;
using Alcifra.Pass.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Pass;

/// <summary>
/// Builds and runs <c>apass</c> — a pass-like password store in a terminal, sealed on the machine and opened only
/// with the hardware key (ADR 0964).
/// </summary>
/// <remarks>
/// Its own type rather than top-level statements so the wiring can be EXERCISED: what needs a test is not which
/// verbs exist but where each kind of output goes. <c>show</c> prints the password to stdout for a pipeline, and
/// <c>login</c> prints shell exports for <c>eval</c> — so anything else on stdout is a defect, and errors belong
/// on stderr through the logger (ADR 0906).
/// </remarks>
public static class PassApp
{
    /// <summary>The hidden verb the shell completion scripts call.</summary>
    public const string CompleteVerb = "__complete";

    /// <summary>The hidden verb the browser's native-messaging manifest launches: the autofill host.</summary>
    public const string BrowserHostVerb = "__browser-host";

    public static int Run(string[] args)
    {
        var verbose = args.Contains(PlainConsoleLogging.VerboseFlag, StringComparer.Ordinal);
        using var logging = PlainConsoleLogging.CreateFactory(verbose);
        PassLog.Factory = logging;
        ApiClientSettings.Logger = logging.CreateLogger("apass");

        // The PIN prompt is a property the host assigns (ADR 0730): the card code cannot own a terminal dialog,
        // and a tool that is not at a terminal declines rather than writing a prompt into a pipe.
        CardSession.PinPrompt = PinPrompt.AskAsync;

        if (args.Length > 0 && args[0] == CompleteVerb)
        {
            // Costs no renewal and extends nothing: a TAB is not a command (ADR 1071).
            CliSession.LoadIntoEnvironmentAsync(renew: false).GetAwaiter().GetResult();
            return Completion.RunAsync([.. args[1..]], CancellationToken.None).GetAwaiter().GetResult();
        }

        if (args.Length > 0 && args[0] == Clipboard.ClearVerb)
        {
            // The detached half of --clip: waits, then clears the clipboard if it still holds the copied secret.
            return Clipboard.RunClearAsync([.. args[1..]]).GetAwaiter().GetResult();
        }

        if (args.Length > 0 && args[0] == BrowserHostVerb)
        {
            // The browser speaks on stdin/stdout for as long as its port is open. Nothing but the protocol may be
            // written to stdout, which is why the logger (stderr) is the only other output here.
            var host = new AutofillHost(new PassAutofillStore(), logging.CreateLogger("apass.browser"), "apass");
            host.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        }

        if (args.Length > 0 && args[0] is not ("login" or "logout" or "completion" or "--help" or "-h"))
        {
            CliSession.LoadIntoEnvironmentAsync(renew: true).GetAwaiter().GetResult();
        }

        // With the shared registrar: without one, Spectre cannot construct a command that takes a logger (#2042).
        var app = new CommandApp(TypeRegistrar.WithLogging(logging));
        app.Configure(config =>
        {
            config.SetApplicationName("apass");
            // `--version` (issue #2556), the same one implementation alcifra uses. The server's version is whoami's row.
            config.SetApplicationVersion(Alcifra.Presentation.VersionPair.Running(typeof(PassApp).Assembly));
            config.SetExceptionHandler((exception, _) => Fail(logging, exception));

            config.AddCommand<LoginCommand>("login")
                .WithDescription("Sign in to an installation; the session is kept for this tool and alcifra.");
            config.AddCommand<LogoutCommand>("logout")
                .WithDescription("End the session, on the installation and on this machine.");
            config.AddCommand<WhoAmICommand>("whoami")
                .WithDescription("Name the installation and the person the session acts as, and their hardware keys.");
            config.AddCommand<LsCommand>("ls")
                .WithDescription("List a folder's folders and entries.");
            config.AddCommand<FindCommand>("find")
                .WithDescription("Print every path containing the text.");
            config.AddCommand<ShowCommand>("show")
                .WithDescription("Print an entry's fields in the form's order, opened with your card.");
            config.AddCommand<PasswordCommand>("password")
                .WithDescription("Print an entry's password alone, opened with your card.");
            config.AddCommand<OtpCommand>("otp")
                .WithDescription("Print an entry's current verification code, opened with your card.");
            config.AddCommand<InsertCommand>("insert")
                .WithDescription("File a new secret, read from stdin, sealed to the store's readers.");
            config.AddCommand<GenerateCommand>("generate")
                .WithDescription("Generate a password, file it, and print it.");
            config.AddCommand<EditCommand>("edit")
                .WithDescription("Open an entry in your editor and file what you save as a new version.");
            config.AddCommand<RmCommand>("rm")
                .WithDescription("Delete an entry (the archive's own delete rules apply).");
            config.AddCommand<ResealCommand>("reseal")
                .WithDescription("Seal a store's entries again to its readers' current certificates.");
            config.AddCommand<AudienceCommand>("audience")
                .WithDescription("Show or change who a store is encrypted for, and re-seal it.");
            config.AddCommand<CompletionCommand>("completion")
                .WithDescription("Print the shell completion script (bash, zsh, fish).");
            // The CI/CD store (ADR 1084): pipeline secrets kept sealed, set on their repositories with gh.
            config.AddBranch("cicd", cicd =>
            {
                cicd.SetDescription("Keep CI/CD secrets sealed in a CI/CD store, and set them on their repositories.");
                cicd.AddCommand<CiCdLsCommand>("ls")
                    .WithDescription("Name the stores you can read, or list one store's secrets, keys and targets. Needs no key.");
                cicd.AddCommand<CiCdApplyCommand>("apply")
                    .WithDescription("List what is missing or stale; apply with <entry> or --all-entries, and --target or --all-targets. Needs no key to list.");
                cicd.AddCommand<CiCdShowCommand>("show")
                    .WithDescription("Print one value of a secret, or --save it as the file it was.");
                cicd.AddCommand<CiCdSetCommand>("set")
                    .WithDescription("Make a secret, or replace it whole: --target, --secret, --from-file, --variable.");
                cicd.AddCommand<CiCdAudienceCommand>("audience")
                    .WithDescription("Show or change who a CI/CD store is encrypted for, and re-seal it.");
                cicd.AddCommand<CiCdResealCommand>("reseal")
                    .WithDescription("Seal a CI/CD store's secrets again to its readers' current certificates.");
            });
            config.AddBranch("browser", browser =>
            {
                browser.SetDescription("Browser autofill: register this tool as the browser's host.");
                browser.AddCommand<BrowserInstallCommand>("install")
                    .WithDescription("Register apass as the autofill host for Chrome or Edge.");
            });
        });

        return app.Run([.. args.Where(a => a != PlainConsoleLogging.VerboseFlag)]);
    }

    /// <summary>Four kinds of failure, told apart — calling them all "an error" is how a tool starts lying.</summary>
    // The one failure-to-exit-code mapping (ADR 1130, ExitCodes): every scenario its own number — a wrong command line
    // (2), an unreachable installation (3), a refusal or domain failure whose reason is written (4) and a bug (5).
    // Pinned by ExitCodeTests; a new scenario takes a NEW code, never another's.
    internal static int Fail(ILoggerFactory logging, Exception exception)
    {
        var log = logging.CreateLogger("apass");
        switch (exception)
        {
            case PassException e:
                log.LogError("{Message}", e.Message);
                return ExitCodes.Failed;
            case DeviceFlowException e:
                log.LogError("{Message}", e.Message);
                return ExitCodes.Failed;
            case Exception e when e is PasswordEntryCreationWithheldException or PasswordStoreHasNoRecipientsException or PasswordEntryEmptyException:
                // The shared client's refusals carry their sentence (ADR 0982): a state of the store, not a bug.
                log.LogError("{Message}", e.Message);
                return ExitCodes.Failed;
            case EnvelopeNotOpenedException e:
                // A state of THIS MACHINE, not a bug (#2799): the card path's opener says "no card in a reader holds a
                // key this entry is sealed to", and the default branch used to print only the TYPE — discarding the
                // one sentence that explained the refusal. Keep the sentence, and say what to do about it.
                log.LogError("{Message}. Insert the smart card that holds an enrolled certificate, then try again.", e.Message);
                return ExitCodes.Failed;
            case ApiActionException e:
                // Any other refusal the server answered: the client already put it into a sentence, in the reader's
                // language (ApiWire.ThrowIfProblemAsync). Naming only the type hid what was refused.
                log.LogError("{Message}", e.Message);
                return ExitCodes.Failed;
            case CommandRuntimeException e:
                // Spectre's parse/validation failure: the command line was wrong, not the installation.
                log.LogError("{Message}", e.Message);
                return ExitCodes.Usage;
            case HttpRequestException e:
                log.LogError("The installation could not be reached: {Message}", e.Message);
                return ExitCodes.Unreachable;
            default:
                log.LogError(exception, "Unexpected {Type}", exception.GetType().Name);
                return ExitCodes.Unexpected;
        }
    }
}
