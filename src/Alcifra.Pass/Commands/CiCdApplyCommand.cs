using System.ComponentModel;
using Alcifra.ApiClient.CiCd;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.Pass.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

public sealed class CiCdApplySettings : SessionSettings
{
    [CommandArgument(0, "<store>")]
    [Description("The CI/CD store, by its name (Apple), or by 'Parent / Name' where names repeat.")]
    public string Store { get; init; } = string.Empty;

    [CommandArgument(1, "[entry]")]
    [Description("One secret of the store, e.g. AppleNotarisationSettings. Its keys are set on its targets.")]
    public string? Entry { get; init; }

    [CommandOption("--all-entries")]
    [Description("Apply every entry of the store, not just a named one.")]
    public bool AllEntries { get; init; }

    [CommandOption("--target <TARGET>")]
    [Description("Only this target, e.g. github:HebelConsulting/Alcifra.")]
    public string? Target { get; init; }

    [CommandOption("--all-targets")]
    [Description("Apply to every target the selected entries name.")]
    public bool AllTargets { get; init; }

    [CommandOption("--dry-run")]
    [Description("Report and set nothing (the default); kept so a script reads explicitly.")]
    public bool DryRun { get; init; }
}

/// <summary>
/// Lists, and on request sets, a CI/CD store's secrets and variables on their targets (ADR 1084): what is missing, or
/// older on the target than the secret's last change, and nothing else. <c>apply &lt;store&gt;</c> alone LISTS the plan —
/// entries with the targets each key goes to — and sets nothing; applying takes an explicit scope, an entry
/// (<c>&lt;entry&gt;</c>) or <c>--all-entries</c>, and a target (<c>--target</c>, or <c>--all-targets</c>) (owner
/// decision, 2026-12-02: a destructive default is what this explicit scope exists to prevent). A switch may be omitted
/// when there is nothing to choose between: <c>--all-entries</c> when the store holds at most one entry, and the target
/// switch when the selected entries name at most one target (owner decision, 2026-12-07, ADR 1143). One PIN per run once
/// the scope is complete; each value goes to <c>gh</c> on its standard input and is never printed.
/// </summary>
public sealed class CiCdApplyCommand(ILogger<CiCdApplyCommand> logger) : AsyncCommand<CiCdApplySettings>
{
    /// <summary>The platform; a test hands in its own.</summary>
    internal static Func<ILogger, ICiCdPlatform> Platform { get; set; } = log => new GitHubCli(log);

    /// <summary>What the entry axis still needs: null when it is complete, and also when the store holds at most ONE
    /// entry — there is nothing to choose between (owner decision 2026-12-07, ADR 1143). Naming it twice is refused.</summary>
    internal static string? MissingEntryScope(bool entryNamed, bool allEntries, int entryCount)
    {
        if (entryNamed && allEntries)
        {
            throw new PassException("Name an entry, or --all-entries — not both.");
        }

        return entryNamed || allEntries || entryCount <= 1 ? null : "an entry, or --all-entries";
    }

    /// <summary>What the target axis still needs: null when it is complete, and also when the selected entries name at
    /// most ONE target — the switch exists so SEVERAL targets are never set unwittingly, and with one there is nothing
    /// to guard (owner decision 2026-12-07, ADR 1143). The count is resolved from the store's plain index, so this needs
    /// no key.</summary>
    internal static string? MissingTargetScope(bool targetNamed, bool allTargets, int targetCount)
    {
        if (targetNamed && allTargets)
        {
            throw new PassException("Name a target with --target, or --all-targets — not both.");
        }

        return targetNamed || allTargets || targetCount <= 1 ? null : "--target <TARGET>, or --all-targets";
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, CiCdApplySettings settings, CancellationToken cancellationToken)
    {
        // The opener is inert until an ENTRY is actually opened, so listing — and resolving the scope from the store's
        // plain index — never touches the card and never asks for a PIN.
        using var session = Session.FromEnvironment(new CardOpener(), settings.Url);
        var store = await CiCdStores.StoreAsync(session, settings.Store, cancellationToken);

        // Entries are addressed by PATH (#2663): the store's tree is read once, and each entry's resource is followed
        // for its plain index (targets and key names need no key, ADR 1084) — one request per entry, where the
        // descendant listing carries no index data.
        var rows = await new StoreCatalog(session).RowsAsync(store, refresh: false, cancellationToken);
        var byPath = new Dictionary<string, PasswordEntryInfo>(StringComparer.Ordinal);
        foreach (var row in rows.Where(r => !r.IsFolder))
        {
            var item = await session.CiCd.GetEntryAsync(row.Href, cancellationToken);
            if (item.CiCd is not null)
            {
                byPath[row.Path] = item;
            }
        }

        var all = byPath.Keys.Order(StringComparer.Ordinal).ToList();
        var entries = settings.Entry is { Length: > 0 } named
            ? [PasswordTree.Normalise(named) is var normalised && byPath.ContainsKey(normalised)
                ? normalised
                : throw new PassException($"'{store.Label}' holds no secret at '{normalised}'. Its entries: {string.Join(", ", all)}.")]
            : all;

        var storeTargets = entries.SelectMany(e => byPath[e].CiCd!.Targets).Distinct(StringComparer.Ordinal).ToList();
        // Both axes are resolved from the store's plain index (names and targets need no key, ADR 1084): a switch is
        // demanded only where there is actually a choice to make.
        var missing = MissingEntryScope(settings.Entry is { Length: > 0 }, settings.AllEntries, all.Count)
            ?? MissingTargetScope(settings.Target is { Length: > 0 }, settings.AllTargets, storeTargets.Count);
        var willApply = missing is null && !settings.DryRun;
        if (settings.Target is { Length: > 0 } wanted && !storeTargets.Contains(wanted, StringComparer.Ordinal))
        {
            throw new PassException($"'{store.Label}' names no target '{wanted}'. Its targets: {string.Join(", ", storeTargets)}.");
        }

        var targets = new Dictionary<string, CiCdTargetState>(StringComparer.Ordinal);
        foreach (var target in storeTargets.Where(t => settings.Target is null || string.Equals(t, settings.Target, StringComparison.Ordinal)))
        {
            targets[target] = await Platform(logger).ReadAsync(target, cancellationToken);
        }

        var steps = CiCdPlan.For([.. entries.Select(e => (e, byPath[e].CiCd!))], targets, settings.Target);
        var due = steps.Where(s => s.State != CiCdKeyState.Unchanged).ToList();
        foreach (var step in steps)
        {
            logger.LogInformation("{Entry} {Key} on {Target}: {State}", step.Entry, step.Key, step.Target,
                step.State switch { CiCdKeyState.Missing => "missing", CiCdKeyState.Stale => "stale", _ => "unchanged" });
        }

        if (!willApply)
        {
            if (missing is not null)
            {
                logger.LogInformation("{Due} of {Total} to set. Nothing was set: name {Missing} to apply.", due.Count, steps.Count, missing);
            }
            else
            {
                logger.LogInformation("{Due} of {Total} to set (dry run: nothing set).", due.Count, steps.Count);
            }

            return 0;
        }

        // Opened once per entry that has a secret to set: one PIN, held by the card session for the run.
        var opened = new Dictionary<string, OpenedCiCdEntry>(StringComparer.Ordinal);
        foreach (var step in due)
        {
            var entry = byPath[step.Entry];
            if (step.IsVariable)
            {
                var value = Alcifra.Presentation.CiCdEntryRules.SplitVariable(entry.CiCd!.Variables.First(v => v.StartsWith($"{step.Key}=", StringComparison.Ordinal)))!.Value.Value;
                await Platform(logger).SetVariableAsync(step.Target, step.Key, value, cancellationToken);
            }
            else
            {
                if (!opened.TryGetValue(step.Entry, out var content))
                {
                    content = await session.CiCd.OpenAsync(entry, cancellationToken);
                    opened[step.Entry] = content;
                }

                var secret = content.Content.Secrets.Single(s => s.Name == step.Key);
                // A file is sent base64-encoded, as a CI secret holds text; its bytes stay raw in the archive.
                var sent = secret.IsFile ? System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(secret.Value)) : secret.Value;
                await Platform(logger).SetSecretAsync(step.Target, step.Key, sent, cancellationToken);
            }

            await session.CiCd.ReportAsync(entry, "applied", step.Key, step.Target, cancellationToken);
            logger.LogInformation("{Entry} {Key} on {Target}: set", step.Entry, step.Key, step.Target);
        }

        logger.LogInformation("{Set} set, {Unchanged} unchanged.", due.Count, steps.Count - due.Count);
        return 0;
    }
}
