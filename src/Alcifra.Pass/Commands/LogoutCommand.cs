using Microsoft.Extensions.Logging;
using Alcifra.ApiClient.Login;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

/// <summary>Ends the session both tools share: revoked on the server, gone from this machine (ADR 1071).</summary>
public sealed class LogoutCommand(ILogger<LogoutCommand> logger) : AsyncCommand<LogoutCommand.Settings>
{
    /// <summary>No options at all: the session file names its own installation.</summary>
    /// <remarks>
    /// CONCRETE, deliberately — the same defect the core tool carried: Spectre instantiates the settings type by
    /// reflection, and the abstract base made <c>apass logout</c> fail before it ran (#2768).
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
