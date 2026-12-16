using System.ComponentModel;
using Alcifra.ApiClient.CiCd;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.ConsoleLogging;
using Alcifra.Pass.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

public sealed class CiCdSetSettings : CiCdSettings
{
    [CommandArgument(0, "<store>")]
    [Description("The CI/CD store, by name.")]
    public string Store { get; init; } = string.Empty;

    [CommandArgument(1, "<path>")]
    [Description("The secret's path inside the store, e.g. Deploy/Prod token: folders are created as needed; made when it does not exist, replaced whole when it does.")]
    public string Path { get; init; } = string.Empty;

    [CommandOption("--target <TARGET>")]
    [Description("Where it is set: github:owner/name or github:owner/name@environment. Repeatable.")]
    public string[] Targets { get; init; } = [];

    [CommandOption("--secret <KEY=VALUE>")]
    [Description("A secret value; KEY=- asks for it with no echo, so it never lands in the shell's history. Repeatable.")]
    public string[] Secrets { get; init; } = [];

    [CommandOption("--from-file <KEY=PATH>")]
    [Description("A secret that is a file, kept as its raw bytes and sent base64-encoded. Repeatable.")]
    public string[] Files { get; init; } = [];

    [CommandOption("--variable <KEY=VALUE>")]
    [Description("A variable: not secret, so not sealed. Repeatable.")]
    public string[] Variables { get; init; } = [];

    public override ValidationResult Validate() =>
        Secrets.Concat(Files).Concat(Variables).FirstOrDefault(p => Alcifra.Presentation.CiCdEntryRules.SplitVariable(p) is null) is { } bad
            ? ValidationResult.Error($"'{bad}' is not KEY=VALUE.")
            : Secrets.Length + Files.Length + Variables.Length == 0
                ? ValidationResult.Error("Give at least one --secret, --from-file or --variable.")
                : ValidationResult.Success();
}

/// <summary>
/// Makes a CI/CD secret, or replaces one whole (ADR 1084): its targets, secret values and variables as given, sealed to the
/// store's audience in one version. Replacing opens the current one first, so the change carries the tag it was read under.
/// </summary>
public sealed class CiCdSetCommand(ILogger<CiCdSetCommand> logger) : AsyncCommand<CiCdSetSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, CiCdSetSettings settings, CancellationToken cancellationToken)
    {
        var secrets = new List<CiCdSecretValue>();
        foreach (var (name, value) in settings.Secrets.Select(s => Alcifra.Presentation.CiCdEntryRules.SplitVariable(s)!.Value))
        {
            var text = value == "-"
                ? SecretInput.ReadHidden($"Value of {name}:", PassLog.For(nameof(SecretInput))) ?? throw new PassException($"No terminal to ask for {name} at.")
                : value;
            secrets.Add(new CiCdSecretValue(name, System.Text.Encoding.UTF8.GetBytes(text), IsFile: false));
        }

        foreach (var (name, path) in settings.Files.Select(f => Alcifra.Presentation.CiCdEntryRules.SplitVariable(f)!.Value))
        {
            secrets.Add(new CiCdSecretValue(name, await File.ReadAllBytesAsync(path, cancellationToken), IsFile: true));
        }

        var content = new CiCdEntryContent(settings.Targets,
            secrets, [.. settings.Variables.Select(v => Alcifra.Presentation.CiCdEntryRules.SplitVariable(v)!.Value).Select(v => new CiCdVariable(v.Name, v.Value))]);
        if (content.Problems is { Count: > 0 } problems)
        {
            throw new PassException($"'{settings.Path}' cannot be saved: {string.Join(", ", problems)}.");
        }

        using var session = Session.FromEnvironment(new CardOpener(), settings.Url);
        var store = await CiCdStores.StoreAsync(session, settings.Store, cancellationToken);

        // The path model is the Password Store's (#2663): the same split, the same cached tree and the same ONE folder
        // walk — a path names a secret, and the missing folders in it are created.
        var (folderPath, secretName) = Passwords.Split(settings.Path);
        if (secretName.Length == 0)
        {
            throw new PassException($"'{settings.Path}' does not name a secret; give a path like Deploy/Prod token.");
        }

        var catalog = new StoreCatalog(session);
        var rows = await catalog.RowsAsync(store, settings.Refresh, cancellationToken);
        var existing = rows.FirstOrDefault(r => string.Equals(r.Path, PasswordTree.Normalise(settings.Path), StringComparison.Ordinal));
        if (existing is { IsFolder: true })
        {
            throw new PassException($"'{existing.Path}' is a folder; name a secret inside it.");
        }

        if (existing is not null)
        {
            var opened = await session.CiCd.OpenAsync(await session.CiCd.GetEntryAsync(existing.Href, cancellationToken), cancellationToken);
            await session.CiCd.SaveAsync(opened, content, cancellationToken);
            logger.LogInformation("Replaced {Path} in {Store}: {Secrets} secret(s), {Variables} variable(s), {Targets} target(s).",
                existing.Path, store.Label, secrets.Count, settings.Variables.Length, settings.Targets.Length);
        }
        else
        {
            var folder = await StoreFolders.EnsureAsync(session, store, rows, folderPath, cancellationToken);
            await session.CiCd.CreateAsync(folder, secretName, content, cancellationToken);
            logger.LogInformation("Made {Path} in {Store}: {Secrets} secret(s), {Variables} variable(s), {Targets} target(s).",
                settings.Path, store.Label, secrets.Count, settings.Variables.Length, settings.Targets.Length);
        }

        // The new or replaced secret must show in the next ls/show/apply on this machine at once: the tree cache
        // written before the write would otherwise hide it for up to five minutes (#2799).
        catalog.Forget(store.Id);
        return 0;
    }
}
