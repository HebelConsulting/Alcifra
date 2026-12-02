using System.ComponentModel;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.Pass.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

public sealed class CiCdLsSettings : SessionSettings
{
    [CommandArgument(0, "[store]")]
    [Description("The CI/CD store to list; without it, the stores you can read are named.")]
    public string? Store { get; init; }
}

/// <summary>
/// What a CI/CD store holds (ADR 1084): the stores the signed-in person can read, or one store's secrets with their
/// keys and targets. Plain index data only — names, targets and variable NAMES — so the command needs no key; a value
/// is <c>cicd show</c>'s business.
/// </summary>
/// <remarks>
/// The listing exists because discovery did not: before it, the only way to learn a store's name was to guess wrong at
/// <c>apply</c> and read the error (owner report, 2026-12-02).
/// </remarks>
public sealed class CiCdLsCommand(ILogger<CiCdLsCommand> logger) : AsyncCommand<CiCdLsSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, CiCdLsSettings settings, CancellationToken cancellationToken)
    {
        using var session = Session.FromEnvironment(url: settings.Url);   // index data only: no key

        if (settings.Store is not { Length: > 0 })
        {
            var stores = await session.CiCd.ListStoresAsync(cancellationToken);
            if (stores.Count == 0)
            {
                logger.LogInformation("You can read no CI/CD store here.");
                return 0;
            }

            foreach (var store in stores)
            {
                logger.LogInformation("{Store}", store.DisplayName);
            }

            return 0;
        }

        var opened = await CiCdStores.StoreAsync(session, settings.Store, cancellationToken);
        var entries = opened.Items.Where(i => !i.IsFolder && i.CiCd is not null).ToList();
        if (entries.Count == 0)
        {
            logger.LogInformation("'{Store}' holds no secrets.", opened.Label);
            return 0;
        }

        foreach (var entry in entries)
        {
            logger.LogInformation("{Line}", DescribeEntry(entry.Name, entry.CiCd!));
        }

        return 0;
    }

    /// <summary>One entry as a line: its secret keys (a file in brackets), its variable NAMES, and its targets.</summary>
    internal static string DescribeEntry(string name, CiCdIndexInfo index)
    {
        var keys = index.SecretKeys.Count == 0
            ? "none"
            : string.Join(", ", index.SecretKeys.Select(k => index.FileKeys.Contains(k) ? $"{k} [file]" : k));
        var variables = index.Variables.Count == 0
            ? "none"
            : string.Join(", ", index.Variables.Select(v => v.Split('=')[0]));
        var targets = index.Targets.Count == 0 ? "none" : string.Join(", ", index.Targets);
        return $"{name}: keys {keys}; variables {variables}; targets {targets}";
    }
}
