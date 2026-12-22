using System.ComponentModel;
using System.Globalization;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class OfflineResolveSettings : OfflineSettings
{
    public static readonly string[] ActionNames =
    [
        "keep-server", "keep-local", "keep-both", "edit-field", "file-duplicate", "merge-duplicate",
        "merge-tool", "retarget", "retarget-version", "retarget-new", "discard",
    ];

    [CommandArgument(0, "<CHANGE>")]
    [Description("The conflicted or refused change to resolve: its idempotency key or sequence number from `alcifra offline changes`.")]
    public required string Change { get; init; }

    [CommandOption("--action <ACTION>")]
    [Description("keep-server, keep-local, keep-both, edit-field, file-duplicate, merge-duplicate, merge-tool, retarget, retarget-version, retarget-new or discard.")]
    public required string Action { get; init; }

    [CommandOption("--value <VALUE>")]
    [Description("With edit-field: the merged index-field value; repeat for a multi-value field.")]
    public string[] Values { get; init; } = [];

    [CommandOption("--duplicate <ID>")]
    [Description("With merge-duplicate: the existing document to merge into (one of the conflict's candidates).")]
    public Guid? Duplicate { get; init; }

    [CommandOption("--parent <ID>")]
    [Description("With retarget or retarget-new: the destination folder's id.")]
    public Guid? Parent { get; init; }

    [CommandOption("--document <ID>")]
    [Description("With retarget-version: the existing document to file the version on.")]
    public Guid? Document { get; init; }

    [CommandOption("--name <NAME>")]
    [Description("With retarget-new: the new document's name (defaults to the conflicted document's name).")]
    public string? Name { get; init; }

    [CommandOption("--mask-version <ID>")]
    [Description("With retarget-new: the mask version to assign the new document.")]
    public Guid? MaskVersion { get; init; }

    [CommandOption("--no-cascade")]
    [Description("With discard: keep changes that depend on this one, removing only their dependency on it.")]
    public bool NoCascade { get; init; }

    public string NormalizedAction => Action.Trim().ToLowerInvariant();

    public override ValidationResult Validate() =>
        !ActionNames.Contains(NormalizedAction, StringComparer.Ordinal)
            ? ValidationResult.Error($"Unknown --action '{Action}'. Use one of: {string.Join(", ", ActionNames)}.")
            : NormalizedAction switch
            {
                "edit-field" when Values.Length == 0 => ValidationResult.Error("edit-field needs at least one --value <VALUE>."),
                "retarget" when Parent is null => ValidationResult.Error("retarget needs --parent <FOLDER_ID>."),
                "retarget-version" when Document is null => ValidationResult.Error("retarget-version needs --document <DOCUMENT_ID>."),
                "retarget-new" when Parent is null => ValidationResult.Error("retarget-new needs --parent <FOLDER_ID>."),
                _ => ValidationResult.Success(),
            };
}

/// <summary>
/// Resolves one conflicted or refused offline change through the shared resolver (ADR 1230 slice 5, ADR 1246): keep
/// server/local/both, a merged index-field value, file a duplicate as new or merge it into an existing candidate,
/// three-way merge a version with the configured external tool, re-target a locally created item or version, or
/// discard it. The journal entry is rewritten with a fresh idempotency key so the next sync re-submits it.
/// </summary>
public sealed class OfflineResolveCommand(ILogger<OfflineResolveCommand> logger) : OfflineSurface.Command<OfflineResolveSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineResolveSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var sync = OfflineSurface.OpenSyncSession(workspace);
        var entry = await OfflineSurface.FindEntryAsync(workspace.Store, settings.Change, cancellationToken);
        var row = (await sync.ListChangesAsync(cancellationToken)).Rows
            .FirstOrDefault(r => r.Entry.IdempotencyKey == entry.IdempotencyKey);
        var conflict = row?.Conflict;
        var action = settings.NormalizedAction;
        var key = entry.IdempotencyKey;

        OfflineChangeList resolved = action switch
        {
            "keep-server" => await sync.KeepServerAsync(key, cancellationToken),
            "discard" => await sync.DiscardAsync(key, cascadeDependants: !settings.NoCascade, cancellationToken),
            "keep-local" => await sync.KeepLocalAsync(key, RequireConflict(row, "keep-local"), cancellationToken),
            "keep-both" => await sync.KeepBothAsync(key, RequireConflict(row, "keep-both"), cancellationToken),
            "edit-field" => await sync.EditMergedIndexFieldAsync(key, RequireConflict(row, "edit-field"), settings.Values, cancellationToken),
            "file-duplicate" => await sync.FileDuplicateAsNewAsync(key, RequireConflict(row, "file-duplicate"), cancellationToken),
            "merge-duplicate" => await MergeDuplicateAsync(workspace, sync, entry, settings, conflict, cancellationToken),
            "merge-tool" => await MergeWithToolAsync(workspace, sync, entry, settings, row, cancellationToken),
            "retarget" => await sync.RetargetAsync(key, settings.Parent!.Value, cancellationToken),
            "retarget-version" => await RetargetVersionAsync(workspace, sync, entry, settings, cancellationToken),

            "retarget-new" => await sync.RetargetVersionAsNewDocumentAsync(
                key, settings.Parent!.Value, RetargetName(row, settings), settings.MaskVersion, cancellationToken),
            _ => throw new CliException($"Unknown action '{action}'."),
        };

        Logger.LogInformation("Resolved change {Sequence} ({Operation}) with {Action}; {Remaining} pending change(s) remain.",
            entry.Sequence, entry.Operation, action, resolved.Rows.Count);
        return ExitCodes.Success;
    }

    private static OfflineSyncConflict RequireConflict(OfflineChangeRow? row, string action)
    {
        if (row?.Conflict is { } conflict)
        {
            return conflict;
        }

        var state = row?.State ?? "missing";
        throw new CliException(
            $"--action {action} needs a conflicted change; this change is '{state}'. "
            + "Use keep-server, discard, retarget or retarget-new on a refused change.");
    }

    private async Task<OfflineChangeList> MergeDuplicateAsync(
        OfflineWorkspace workspace, OfflineSyncSession sync, SyncJournalEntry entry,
        OfflineResolveSettings settings, OfflineSyncConflict? conflict, CancellationToken cancellationToken)
    {
        if (conflict is not { Kind: "content" })
        {
            throw new CliException("merge-duplicate needs a duplicate-content conflict on a new document.");
        }

        var candidates = conflict.Duplicates ?? [];
        var candidate = settings.Duplicate is { } chosen
            ? candidates.FirstOrDefault(d => d.Id == chosen)
                ?? throw new CliException($"No duplicate candidate {chosen} on this conflict. Candidates: {Candidates(candidates)}")
            : candidates.Count == 1
                ? candidates[0]
                : throw new CliException(candidates.Count == 0
                    ? "The duplicate conflict names no existing document to merge into."
                    : $"Choose the existing document with --duplicate <ID>. Candidates: {Candidates(candidates)}");
        if (string.IsNullOrWhiteSpace(candidate.Href))
        {
            throw new CliException($"The duplicate candidate '{candidate.Name}' advertises no document address.");
        }

        var core = settings.RequireOnlineCore(workspace.State.ApiRoot);
        var candidateState = await OfflineDuplicateCandidateState.LoadAsync(core, candidate.Href, cancellationToken);
        var journal = await workspace.Store.ReadJournalAsync(cancellationToken);
        var proposedDocument = entry.Target.DocumentId;
        var selected = journal
            .Where(e => e.IdempotencyKey != entry.IdempotencyKey && proposedDocument is not null
                && e.Target.DocumentId == proposedDocument)
            .Select(e => e.IdempotencyKey)
            .ToList();
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        return await sync.MergeDuplicateAsync(editor.BaseState, entry.IdempotencyKey, conflict, candidateState, selected, cancellationToken);
    }

    private async Task<OfflineChangeList> MergeWithToolAsync(
        OfflineWorkspace workspace, OfflineSyncSession sync, SyncJournalEntry entry,
        OfflineResolveSettings settings, OfflineChangeRow? row, CancellationToken cancellationToken)
    {
        if (row?.Conflict is not { } conflict || conflict.Kind != "version" || entry.Operation != SyncOperationKind.NewVersion)
        {
            throw new CliException("merge-tool resolves a version conflict on a new-version change; this change is not one.");
        }

        var mergeTool = OfflineSyncDeviceSettingsFile.Load().MergeToolCommand;
        if (string.IsNullOrWhiteSpace(mergeTool))
        {
            throw new CliException(
                "No external merge tool is configured. Run: alcifra offline settings set --merge-tool "
                + "'<command with {base} {local} {server} {result}>'.");
        }

        var payload = SyncJournal.PayloadOf<NewVersionPayload>(entry);
        var local = await workspace.Store.ReadLocalBlobAsync(payload.Sha256, cancellationToken)
            ?? throw new CliException("The local version content is missing from the working store.");
        var baseContent = entry.Base?.Sha256 is { Length: > 0 } baseSha
            ? await workspace.Store.Base.ReadAsync($"blobs/{baseSha}", cancellationToken)
            : null;
        if (baseContent is null)
        {
            throw new CliException("The base version content is not in the offline copy, so a three-way merge cannot run.");
        }

        if (entry.Target.DocumentId is not { } documentId || conflict.VersionId is not { } serverVersionId)
        {
            throw new CliException("The version conflict names no server version to merge against.");
        }

        var core = settings.RequireOnlineCore(workspace.State.ApiRoot);
        var server = await OfflineServerContent.DownloadVersionAsync(core, documentId, serverVersionId, cancellationToken);
        return await sync.MergeWithToolAsync(entry.IdempotencyKey, conflict,
            new OfflineMergeToolCommand(mergeTool.Trim()), baseContent, local, server,
            payload.FileExtension, payload.Comment, cancellationToken);
    }

    private static async Task<OfflineChangeList> RetargetVersionAsync(
        OfflineWorkspace workspace, OfflineSyncSession sync, SyncJournalEntry entry,
        OfflineResolveSettings settings, CancellationToken cancellationToken)
    {
        var targetDocument = settings.Document!.Value;
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var targetBase = editor.BaseState.DocumentVersionBase(targetDocument)
            ?? throw new CliException($"The target document {targetDocument:D} is not in the offline copy's base snapshot.");
        return await sync.RetargetVersionAsync(entry.IdempotencyKey, targetDocument, targetBase, cancellationToken);
    }

    private static string RetargetName(OfflineChangeRow? row, OfflineResolveSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Name))
        {
            return settings.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(row?.TargetName) ? "Offline version" : row!.TargetName;
    }

    private static string Candidates(IReadOnlyList<OfflineSyncDuplicateCandidate> duplicates) =>
        duplicates.Count == 0
            ? "(none)"
            : string.Join("; ", duplicates.Select(d => $"{d.Name} ({d.Id:D})"));
}
