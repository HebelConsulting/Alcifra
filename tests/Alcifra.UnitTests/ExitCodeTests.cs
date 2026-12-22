using Alcifra.ApiClient;
using Alcifra.ApiClient.Login;
using Alcifra.Cli;
using Alcifra.Cli.Infrastructure;
using Alcifra.ConsoleLogging;
using Alcifra.Pass;
using Microsoft.Extensions.Logging;

namespace Alcifra.UnitTests;

// ADR 1130's second half: our console applications exit 0 on success and non-zero on EVERY failure, with a DISTINCT
// code per error scenario, the mapping in one place and the codes documented in code (ExitCodes). These tests pin the
// mapping — a scenario that starts sharing another's number fails here before a script misreads it. An interrupted
// run is the POSIX exception: 128+N (130 for SIGINT, 143 for SIGTERM), outside the table and never renumbered.
//
// The USAGE scenario has no public exception constructor to hand (Spectre's CommandRuntimeException is thrown, never
// built), so it is proven the way a user meets it: an unknown command, run through the tool.
[Collection("console")]
public class ExitCodeTests
{
    public static TheoryData<Exception, int> AlcifraScenarios => new()
    {
        { new CliException("The installation refused these credentials (403)."), ExitCodes.Failed },
        { new HttpRequestException("Connection refused"), ExitCodes.Unreachable },
        { new System.Net.Sockets.SocketException(), ExitCodes.Unreachable },
        { new InvalidOperationException("boom"), ExitCodes.Unexpected },
    };

    [Theory]
    [MemberData(nameof(AlcifraScenarios))]
    public void Alcifra_gives_each_failure_scenario_its_own_exit_code(Exception failure, int expected) =>
        Assert.Equal(expected, CliApp.ExitCodeFor(failure));

    [Fact]
    public void Alcifra_answers_a_wrong_command_line_with_the_usage_code() =>
        Assert.Equal(ExitCodes.Usage, CliApp.Run(["definitely-not-a-command"]));

    public static TheoryData<Exception, int> PassScenarios => new()
    {
        { new PassException("The PIN was refused."), ExitCodes.Failed },
        { new DeviceFlowException("The code was not approved."), ExitCodes.Failed },
        { new ApiActionException("You don't have permission to do that here."), ExitCodes.Failed },
        // A sealed entry no local key opens is a state of the machine (#2799): the card path names it, and the
        // tool must not call it a bug.
        { new EnvelopeNotOpenedException("no card in a reader holds a key this entry is sealed to"), ExitCodes.Failed },
        { new HttpRequestException("Connection refused"), ExitCodes.Unreachable },
        { new InvalidOperationException("boom"), ExitCodes.Unexpected },
    };

    [Theory]
    [MemberData(nameof(PassScenarios))]
    public void Apass_gives_each_failure_scenario_its_own_exit_code(Exception failure, int expected) =>
        Assert.Equal(expected, PassApp.Fail(new SilentLoggerFactory(), failure));

    [Fact]
    public void Apass_answers_a_wrong_command_line_with_the_usage_code() =>
        Assert.Equal(ExitCodes.Usage, PassApp.Run(["definitely-not-a-command"]));

    [Fact]
    public void Both_tools_sign_out_when_there_is_no_session()
    {
        // Through the APPS, not the commands: Spectre instantiates the settings type by reflection BEFORE a command
        // runs, and the abstract CommandSettings the two logout commands named made them fail with a
        // MissingMethodException that nothing caught — the session stayed signed in and there was no way out (#2768).
        // The session file is pointed at a path that does not exist, so a real session on this machine is never read,
        // revoked or deleted.
        var file = Path.Combine(Path.GetTempPath(), $"alcifra-logout-{Guid.NewGuid():N}.json");
        var before = Environment.GetEnvironmentVariable(Alcifra.Presentation.WireNames.SessionFileVariable);
        try
        {
            Environment.SetEnvironmentVariable(Alcifra.Presentation.WireNames.SessionFileVariable, file);
            Assert.Equal(ExitCodes.Success, CliApp.Run(["logout"]));
            Assert.Equal(ExitCodes.Success, PassApp.Run(["logout"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Alcifra.Presentation.WireNames.SessionFileVariable, before);
            File.Delete(file);
        }
    }

    [Fact]
    public void The_two_tools_agree_on_every_shared_scenario()
    {
        // A script runs both tools; "unreachable is 3, a bug is 5" must not depend on which one it called.
        var shared = new Exception[]
        {
            new HttpRequestException("Connection refused"),
            new InvalidOperationException("boom"),
        };

        foreach (var failure in shared)
        {
            Assert.Equal(CliApp.ExitCodeFor(failure), PassApp.Fail(new SilentLoggerFactory(), failure));
        }
    }

    [Fact]
    public void No_two_scenarios_share_a_number()
    {
        // The property the vocabulary exists for (ADR 1130): every constant distinct.
        var codes = new[]
        {
            ExitCodes.Success, ExitCodes.PartialFailure, ExitCodes.Usage,
            ExitCodes.Unreachable, ExitCodes.Failed, ExitCodes.Unexpected,
        };

        Assert.Equal(codes.Length, codes.Distinct().Count());
    }

    /// <summary>The mapping under test writes to a logger; the codes are the subject, the sentences are not.</summary>
    private sealed class SilentLoggerFactory : ILoggerFactory, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }

        public void Dispose()
        {
        }
    }
}
