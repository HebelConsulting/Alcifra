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
/// entries with the targets each key goes to — and sets nothing; applying takes an explicit scope on BOTH axes, an entry
/// (<c>&lt;entry&gt;</c>) or <c>--all-entries</c>, and <c>--target</c> or <c>--all-targets</c> (owner decision,
/// 2026-12-02: a destructive default is what this explicit scope exists to prevent). One PIN per run once the scope is
/// complete; each value goes to <c>gh</c> on its standard input and is never printed.
/// </summary>
public sealed class CiCdApplyCommand(ILogger<CiCdApplyCommand> logger) : AsyncCommand<CiCdApplySettings>
{
    /// <summary>The platform; a test hands in its own.</summary>
    internal static Func<ILogger, ICiCdPlatform> Platform { get; set; } = log => new GitHubCli(log);

    /// <summary>What the scope flags resolved to: null when the command may act, else what to add to apply.</summary>
    internal static string? MissingScope(bool entryNamed, bool allEntries, bool targetNamed, bool allTargets)
    {
        if (entryNamed && allEntries)
        {
            throw new PassException("Name an entry, or --all-entries — not both.");
        }

        if (targetNamed && allTargets)
        {
            throw new PassException("Name a target with --target, or --all-targets — not both.");
        }

        return (entryNamed || allEntries, targetNamed || allTargets) switch
        {
            (true, true) => null,
            (false, true) => "an entry, or --all-entries",
            (true, false) => "--target <TARGET>, or --all-targets",
            _ => "an entry (or --all-entries) and --target <TARGET> (or --all-targets)",
        };
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, CiCdApplySettings settings, CancellationToken cancellationToken)
    {
        var missing = MissingScope(settings.Entry is { Length: > 0 }, settings.AllEntries, settings.Target is { Length: > 0 }, settings.AllTargets);
        var willApply = missing is null && !settings.DryRun;
        using var session = Session.FromEnvironment(willApply ? new CardOpener() : null, settings.Url);
        var store = await CiCdStores.StoreAsync(session, settings.Store, cancellationToken);
        var all = store.Items.Where(i => !i.IsFolder && i.CiCd is not null).ToList();

        var entries = settings.Entry is { Length: > 0 } named
            ? [all.SingleOrDefault(i => string.Equals(i.Name, named, StringComparison.OrdinalIgnoreCase))
                ?? throw new PassException($"'{store.Label}' holds no secret named '{named}'. Its entries: {string.Join(", ", all.Select(i => i.Name))}.")]
            : all;

        var storeTargets = entries.SelectMany(e => e.CiCd!.Targets).Distinct(StringComparer.Ordinal).ToList();
        if (settings.Target is { Length: > 0 } wanted && !storeTargets.Contains(wanted, StringComparer.Ordinal))
        {
            throw new PassException($"'{store.Label}' names no target '{wanted}'. Its targets: {string.Join(", ", storeTargets)}.");
        }

        var targets = new Dictionary<string, CiCdTargetState>(StringComparer.Ordinal);
        foreach (var target in storeTargets.Where(t => settings.Target is null || string.Equals(t, settings.Target, StringComparison.Ordinal)))
        {
            targets[target] = await Platform(logger).ReadAsync(target, cancellationToken);
        }

        var steps = CiCdPlan.For([.. entries.Select(e => (e.Name, e.CiCd!))], targets, settings.Target);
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
            var row = entries.Single(e => e.Name == step.Entry);
            var entry = await session.CiCd.GetEntryAsync(row.Href, cancellationToken);
            if (step.IsVariable)
            {
                var value = Alcifra.Presentation.CiCdEntryRules.SplitVariable(row.CiCd!.Variables.First(v => v.StartsWith($"{step.Key}=", StringComparison.Ordinal)))!.Value.Value;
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
