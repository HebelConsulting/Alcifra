using System.ComponentModel;
using Alcifra.Pass.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

public sealed class CiCdAudienceSettings : SessionSettings
{
    [CommandArgument(0, "<store>")]
    [Description("The CI/CD store, by name.")]
    public string Store { get; init; } = string.Empty;

    [CommandOption("--add <NAME>")]
    [Description("Add a reader (a person or a group, by name) to the store's audience. Repeatable.")]
    public string[] Add { get; init; } = [];

    [CommandOption("--remove <NAME>")]
    [Description("Remove a person or a group from the audience (and from its managers). Repeatable.")]
    public string[] Remove { get; init; } = [];

    [CommandOption("--manager <NAME>")]
    [Description("Make a person a manager, adding them to the audience if needed. Repeatable.")]
    public string[] Manager { get; init; } = [];

    [CommandOption("--unmanage <NAME>")]
    [Description("Keep a person in the audience but no longer as a manager. Repeatable.")]
    public string[] Unmanage { get; init; } = [];
}

/// <summary>
/// Shows or changes who a CI/CD store is encrypted for (#2799): the same audience resource, re-seal and output as
/// <c>apass audience</c> for a password store, addressed by the store's positional name.
/// </summary>
public sealed class CiCdAudienceCommand(ILogger<CiCdAudienceCommand> logger) : AsyncCommand<CiCdAudienceSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, CiCdAudienceSettings settings, CancellationToken cancellationToken)
    {
        using var session = Session.FromEnvironment(new CardOpener(), settings.Url);
        var store = await CiCdStores.StoreAsync(session, settings.Store, cancellationToken);
        return await AudienceWorkflow.RunAsync(session, store, settings.Add, settings.Remove, settings.Manager, settings.Unmanage, logger, cancellationToken);
    }
}
