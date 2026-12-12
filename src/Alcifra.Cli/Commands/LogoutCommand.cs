using Microsoft.Extensions.Logging;
using Alcifra.ApiClient.Login;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>Ends the session both tools share: revoked on the server, gone from this machine (ADR 1071).</summary>
public sealed class LogoutCommand(ILogger<LogoutCommand> logger) : AsyncCommand<LogoutCommand.Settings>
{
    /// <summary>No options at all: the session file names its own installation.</summary>
    /// <remarks>
    /// CONCRETE, deliberately. Spectre instantiates the settings type by reflection before the command runs, and the
    /// abstract base it used to name made <c>alcifra logout</c> fail outright — every other command passes a concrete
    /// type, and this one escaped the inventory because it needed no properties (#2768).
    /// </remarks>
    public sealed class Settings : CommandSettings
    {
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        logger.LogInformation("{Outcome}", await CliSession.Default.EndAsync() is { } url ? $"Signed out of {url}." : "No session to end.");
        return 0;
    }
}
