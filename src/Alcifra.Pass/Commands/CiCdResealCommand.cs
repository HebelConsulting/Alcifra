using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Alcifra.Pass.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

public sealed class CiCdResealSettings : CiCdSettings
{
    [CommandArgument(0, "<store>")]
    [Description("The CI/CD store, by name.")]
    public string Store { get; init; } = string.Empty;
}

/// <summary>
/// Re-seals a CI/CD store whose readers changed (ADR 1084): one PIN opens every secret, and each is sealed again to the
/// readers' current certificates — the same shared re-seal path as <c>apass reseal</c> for a Password Store.
/// </summary>
public sealed class CiCdResealCommand(ILogger<CiCdResealCommand> logger) : AsyncCommand<CiCdResealSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, CiCdResealSettings settings, CancellationToken cancellationToken)
    {
        using var session = Session.FromEnvironment(new CardOpener(), settings.Url);
        var store = await CiCdStores.StoreAsync(session, settings.Store, cancellationToken);
        return await ResealWorkflow.RunAsync(session, store, logger, cancellationToken);
    }
}
