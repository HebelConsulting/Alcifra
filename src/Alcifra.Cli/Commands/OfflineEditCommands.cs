using System.ComponentModel;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class OfflineFolderSettings : OfflineSettings
{
    [CommandOption("--parent <ID>")]
    [Description("The folder or repository to create the folder in.")]
    public required Guid Parent { get; init; }

    [CommandOption("--name <NAME>")]
    [Description("The new folder's name.")]
    public required string Name { get; init; }

    [CommandOption("--mask-version <ID>")]
    [Description("The mask version to assign, where the copy carries a typed folder mask.")]
    public Guid? MaskVersion { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Name) ? ValidationResult.Error("Give the folder a --name.") : ValidationResult.Success();
}

/// <summary>Records a new folder in the offline journal; prints its client-generated id on stdout (ADR 1230, ADR 1246).</summary>
public sealed class OfflineFolderCommand(ILogger<OfflineFolderCommand> logger) : OfflineSurface.Command<OfflineFolderSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineFolderSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var outcome = await editor.CreateFolderAsync(settings.Parent, settings.Name, settings.MaskVersion, cancellationToken: cancellationToken);
        var id = outcome.Changed.SingleOrDefault()?.Target.DocumentId
            ?? throw new CliException("The offline journal did not record the new folder.");
        Logger.LogInformation("Recorded new folder '{Name}' ({Id}) under {Parent}.", settings.Name.Trim(), id, settings.Parent);
        OfflineSurface.WriteId(id);
        return ExitCodes.Success;
    }
}

public sealed class OfflineDocumentSettings : OfflineSettings
{
    [CommandOption("--parent <ID>")]
    [Description("The folder or repository to file the document in.")]
    public required Guid Parent { get; init; }

    [CommandOption("--name <NAME>")]
    [Description("The new document's name.")]
    public required string Name { get; init; }

    [CommandOption("--file <PATH>")]
    [Description("Local content for the new document's first version; omit for a document without content.")]
    public string? File { get; init; }

    [CommandOption("--extension <EXT>")]
    [Description("The content's file extension, e.g. .pdf; defaults to the file's own.")]
    public string? Extension { get; init; }

    [CommandOption("--mask-version <ID>")]
    [Description("The mask version to assign.")]
    public Guid? MaskVersion { get; init; }

    [CommandOption("--comment <TEXT>")]
    [Description("The version comment.")]
    public string? Comment { get; init; }

    [CommandOption("--date <yyyy-MM-dd>")]
    [Description("The document date.")]
    public string? Date { get; init; }

    [CommandOption("--time <HH:mm>")]
    [Description("The document time (09:50, 9:50 or 0950).")]
    public string? Time { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Name) ? ValidationResult.Error("Give the document a --name.")
        : File is { Length: > 0 } path && !System.IO.File.Exists(path) ? ValidationResult.Error($"No such file: {path}")
        : !OfflineSurface.IsValidDate(Date) ? ValidationResult.Error($"--date needs yyyy-MM-dd, not '{Date}'.")
        : !OfflineSurface.IsValidTime(Time) ? ValidationResult.Error($"--time needs a time such as 09:50 or 0950, not '{Time}'.")
        : ValidationResult.Success();
}

/// <summary>Records a new document (with optional initial content) in the offline journal; prints its id (ADR 1246).</summary>
public sealed class OfflineDocumentCommand(ILogger<OfflineDocumentCommand> logger) : OfflineSurface.Command<OfflineDocumentSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineDocumentSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var content = settings.File is { Length: > 0 } file
            ? await OfflineSurface.ReadFileAsync(file, cancellationToken)
            : null;
        var extension = settings.Extension
            ?? (settings.File is { Length: > 0 } named ? Path.GetExtension(named) : null);
        var outcome = await editor.CreateDocumentAsync(
            settings.Parent, settings.Name, content, string.IsNullOrWhiteSpace(extension) ? null : extension,
            settings.MaskVersion, settings.Comment, OfflineSurface.ParseDate(settings.Date, "--date"),
            OfflineSurface.ParseTime(settings.Time, "--time"), cancellationToken: cancellationToken);
        var entry = outcome.Changed.SingleOrDefault() ?? throw new CliException("The offline journal did not record the new document.");
        var id = entry.Target.DocumentId ?? throw new CliException("The new document carries no id.");
        Logger.LogInformation("Recorded new document '{Name}' ({Id}) under {Parent}{Content}.",
            settings.Name.Trim(), id, settings.Parent, content is { Length: > 0 } ? $" with {content.Length} byte(s)" : " without content");
        OfflineSurface.WriteId(id);
        return ExitCodes.Success;
    }
}

public sealed class OfflineVersionSettings : OfflineSettings
{
    [CommandOption("--document <ID>")]
    [Description("The document to add a version to.")]
    public required Guid Document { get; init; }

    [CommandOption("--file <PATH>")]
    [Description("The local file to file as the new version.")]
    public required string File { get; init; }

    [CommandOption("--extension <EXT>")]
    [Description("The content's file extension, e.g. .pdf; defaults to the file's own.")]
    public string? Extension { get; init; }

    [CommandOption("--comment <TEXT>")]
    [Description("The version comment.")]
    public string? Comment { get; init; }

    [CommandOption("--date <yyyy-MM-dd>")]
    [Description("The document date.")]
    public string? Date { get; init; }

    [CommandOption("--time <HH:mm>")]
    [Description("The document time (09:50, 9:50 or 0950).")]
    public string? Time { get; init; }

    public override ValidationResult Validate() =>
        !System.IO.File.Exists(File) ? ValidationResult.Error($"No such file: {File}")
        : !OfflineSurface.IsValidDate(Date) ? ValidationResult.Error($"--date needs yyyy-MM-dd, not '{Date}'.")
        : !OfflineSurface.IsValidTime(Time) ? ValidationResult.Error($"--time needs a time such as 09:50 or 0950, not '{Time}'.")
        : ValidationResult.Success();
}

/// <summary>Records a new version of an existing document; prints the proposed version id (ADR 1230, ADR 1246).</summary>
public sealed class OfflineVersionCommand(ILogger<OfflineVersionCommand> logger) : OfflineSurface.Command<OfflineVersionSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineVersionSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var extension = settings.Extension ?? Path.GetExtension(settings.File);
        if (string.IsNullOrWhiteSpace(extension))
        {
            throw new CliException("A version needs a file extension: name a file with an extension or pass --extension.");
        }

        var content = await OfflineSurface.ReadFileAsync(settings.File, cancellationToken);
        var outcome = await editor.CreateVersionAsync(
            settings.Document, content, extension, settings.Comment,
            OfflineSurface.ParseDate(settings.Date, "--date"), OfflineSurface.ParseTime(settings.Time, "--time"),
            cancellationToken: cancellationToken);
        var entry = outcome.Changed.SingleOrDefault() ?? throw new CliException("The offline journal did not record the new version.");
        var id = entry.Target.VersionId ?? throw new CliException("The new version carries no id.");
        Logger.LogInformation("Recorded new version {VersionId} of document {Document} ({Bytes} byte(s)).",
            id, settings.Document, content.Length);
        OfflineSurface.WriteId(id);
        return ExitCodes.Success;
    }
}

public sealed class OfflineRenameSettings : OfflineSettings
{
    [CommandArgument(0, "<DOCUMENT>")]
    [Description("The document or folder to rename.")]
    public required Guid Document { get; init; }

    [CommandOption("--name <NAME>")]
    [Description("The new name.")]
    public required string Name { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Name) ? ValidationResult.Error("Give the new --name.") : ValidationResult.Success();
}

/// <summary>Records a rename of a document or folder (ADR 1246).</summary>
public sealed class OfflineRenameCommand(ILogger<OfflineRenameCommand> logger) : OfflineSurface.Command<OfflineRenameSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineRenameSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.RenameAsync(settings.Document, settings.Name, cancellationToken);
        Logger.LogInformation("Recorded rename of {Document} to '{Name}'.", settings.Document, settings.Name.Trim());
        return ExitCodes.Success;
    }
}

public sealed class OfflineMoveSettings : OfflineSettings
{
    [CommandArgument(0, "<DOCUMENT>")]
    [Description("The document or folder to move.")]
    public required Guid Document { get; init; }

    [CommandOption("--parent <ID>")]
    [Description("The folder or repository to move it under.")]
    public required Guid Parent { get; init; }
}

/// <summary>Records a move of a document or folder (ADR 1246).</summary>
public sealed class OfflineMoveCommand(ILogger<OfflineMoveCommand> logger) : OfflineSurface.Command<OfflineMoveSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineMoveSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.MoveAsync(settings.Document, settings.Parent, cancellationToken);
        Logger.LogInformation("Recorded move of {Document} under {Parent}.", settings.Document, settings.Parent);
        return ExitCodes.Success;
    }
}

public sealed class OfflineDeleteSettings : OfflineSettings
{
    [CommandArgument(0, "<DOCUMENT>")]
    [Description("The document or folder to delete (soft delete to the recycle bin).")]
    public required Guid Document { get; init; }

    [CommandOption("--yes")]
    [Description("Confirms the deletion. Without it nothing is recorded.")]
    public bool Yes { get; init; }
}

/// <summary>Records a delete of a document or folder (restorable soft delete, applied on sync); needs <c>--yes</c> (ADR 1246).</summary>
public sealed class OfflineDeleteCommand(ILogger<OfflineDeleteCommand> logger) : OfflineSurface.Command<OfflineDeleteSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineDeleteSettings settings, CancellationToken cancellationToken)
    {
        if (!settings.Yes)
        {
            throw new CliException($"Nothing deleted: add --yes to record the deletion of {settings.Document:D}.");
        }

        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.DeleteAsync(settings.Document, cancellationToken);
        Logger.LogInformation("Recorded deletion of {Document}.", settings.Document);
        return ExitCodes.Success;
    }
}

public sealed class OfflineFieldSetSettings : OfflineSettings
{
    [CommandArgument(0, "<DOCUMENT>")]
    [Description("The document whose index field to set.")]
    public required Guid Document { get; init; }

    [CommandOption("--field <NAME_OR_ID>")]
    [Description("The index field, by its name on the document's mask or its definition id.")]
    public required string Field { get; init; }

    [CommandOption("--value <VALUE>")]
    [Description("A value for the field; repeat for a multi-value field. Omitted: clear the field.")]
    public string[] Values { get; init; } = [];

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Field) ? ValidationResult.Error("Name the --field to set.") : ValidationResult.Success();
}

/// <summary>Records a new value set for one index field (ADR 1230, ADR 1246).</summary>
public sealed class OfflineFieldSetCommand(ILogger<OfflineFieldSetCommand> logger) : OfflineSurface.Command<OfflineFieldSetSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineFieldSetSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var fieldId = await OfflineEditSurface.ResolveFieldIdAsync(editor, settings.Document, settings.Field, cancellationToken);
        await editor.SetIndexFieldAsync(settings.Document, fieldId, settings.Values, cancellationToken);
        Logger.LogInformation("Recorded index field {Field} ({FieldId}) on {Document} as {Value}.",
            settings.Field, fieldId, settings.Document,
            settings.Values.Length == 0 ? "(cleared)" : string.Join(", ", settings.Values));
        return ExitCodes.Success;
    }
}

public sealed class OfflineTagsSetSettings : OfflineSettings
{
    [CommandArgument(0, "<DOCUMENT>")]
    [Description("The document whose tags to set.")]
    public required Guid Document { get; init; }

    [CommandOption("--tag <TAG>")]
    [Description("A tag the document should carry; repeat for several. The set given replaces the document's tags; none clears them.")]
    public string[] Tags { get; init; } = [];
}

/// <summary>Records a document's complete tag set (ADR 1230, ADR 1246).</summary>
public sealed class OfflineTagsSetCommand(ILogger<OfflineTagsSetCommand> logger) : OfflineSurface.Command<OfflineTagsSetSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineTagsSetSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.SetTagsAsync(settings.Document, settings.Tags, cancellationToken);
        Logger.LogInformation("Recorded tags of {Document}: {Tags}.",
            settings.Document, settings.Tags.Length == 0 ? "(none)" : string.Join(", ", settings.Tags));
        return ExitCodes.Success;
    }
}

public sealed class OfflineChatAddSettings : OfflineSettings
{
    [CommandOption("--document <ID>")]
    [Description("The document to comment on.")]
    public required Guid Document { get; init; }

    [CommandOption("--body <TEXT>")]
    [Description("The chat message's text.")]
    public required string Body { get; init; }

    [CommandOption("--parent <MESSAGE_ID>")]
    [Description("Reply to this chat message.")]
    public Guid? Parent { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Body) ? ValidationResult.Error("Give the message text with --body <TEXT>.") : ValidationResult.Success();
}

/// <summary>Records an offline chat message (or a reply); prints the message id on stdout (ADR 1230, ADR 1246).</summary>
public sealed class OfflineChatAddCommand(ILogger<OfflineChatAddCommand> logger) : OfflineSurface.Command<OfflineChatAddSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineChatAddSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var outcome = await editor.AddChatMessageAsync(settings.Document, settings.Body, settings.Parent, cancellationToken: cancellationToken);
        var id = outcome.Changed.SingleOrDefault()?.Target.ChatMessageId
            ?? throw new CliException("The offline journal did not record the chat message.");
        Logger.LogInformation("Recorded chat message {MessageId} on {Document}.", id, settings.Document);
        OfflineSurface.WriteId(id);
        return ExitCodes.Success;
    }
}

public sealed class OfflineChatEditSettings : OfflineSettings
{
    [CommandOption("--document <ID>")]
    [Description("The document whose chat message is edited.")]
    public required Guid Document { get; init; }

    [CommandOption("--message <MESSAGE_ID>")]
    [Description("The chat message to edit (must be the caller's own).")]
    public required Guid Message { get; init; }

    [CommandOption("--body <TEXT>")]
    [Description("The message's new text.")]
    public required string Body { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Body) ? ValidationResult.Error("Give the new message text with --body <TEXT>.") : ValidationResult.Success();
}

/// <summary>Records an offline edit of a chat message (#2952, ADR 1251); prints the message id on stdout.</summary>
public sealed class OfflineChatEditCommand(ILogger<OfflineChatEditCommand> logger) : OfflineSurface.Command<OfflineChatEditSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineChatEditSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.EditChatMessageAsync(settings.Document, settings.Message, settings.Body, cancellationToken);
        Logger.LogInformation("Recorded an edit of chat message {MessageId} on {Document}.", settings.Message, settings.Document);
        OfflineSurface.WriteId(settings.Message);
        return ExitCodes.Success;
    }
}

public sealed class OfflineReferenceAddSettings : OfflineSettings
{
    [CommandOption("--folder <ID>")]
    [Description("The folder to place the reference in.")]
    public required Guid Folder { get; init; }

    [CommandOption("--target <ID>")]
    [Description("The document to reference.")]
    public required Guid Target { get; init; }
}

/// <summary>Records a reference to a document in a folder; prints the reference id (ADR 1230, ADR 1246).</summary>
public sealed class OfflineReferenceAddCommand(ILogger<OfflineReferenceAddCommand> logger) : OfflineSurface.Command<OfflineReferenceAddSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineReferenceAddSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var outcome = await editor.AddReferenceAsync(settings.Folder, settings.Target, cancellationToken: cancellationToken);
        var id = outcome.Changed.SingleOrDefault()?.Target.ReferenceId
            ?? throw new CliException("The offline journal did not record the reference.");
        Logger.LogInformation("Recorded reference {ReferenceId} to {Target} in {Folder}.", id, settings.Target, settings.Folder);
        OfflineSurface.WriteId(id);
        return ExitCodes.Success;
    }
}

public sealed class OfflineReferenceRemoveSettings : OfflineSettings
{
    [CommandOption("--folder <ID>")]
    [Description("The folder holding the reference.")]
    public required Guid Folder { get; init; }

    [CommandOption("--reference <ID>")]
    [Description("The reference id to remove.")]
    public required Guid Reference { get; init; }
}

/// <summary>Records the removal of a reference from a folder (ADR 1246).</summary>
public sealed class OfflineReferenceRemoveCommand(ILogger<OfflineReferenceRemoveCommand> logger) : OfflineSurface.Command<OfflineReferenceRemoveSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineReferenceRemoveSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.RemoveReferenceAsync(settings.Folder, settings.Reference, cancellationToken);
        Logger.LogInformation("Recorded removal of reference {Reference} from {Folder}.", settings.Reference, settings.Folder);
        return ExitCodes.Success;
    }
}

/// <summary>Helpers shared by the offline edit commands.</summary>
internal static class OfflineEditSurface
{
    /// <summary>Resolves an index field given by name (on the document's mask) or by its definition id.</summary>
    public static async Task<Guid> ResolveFieldIdAsync(
        OfflineEditSession editor, Guid documentId, string field, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(field.Trim(), out var id))
        {
            return id;
        }

        var archive = await OfflineArchive.OpenAsync(await editor.SnapshotAsync(cancellationToken), cancellationToken);
        var candidates = new List<(Guid Id, string Name)>();
        if (archive.MaskOf(documentId) is { } mask)
        {
            candidates.AddRange(mask.Fields.Select(f => (f.Id, f.Name)));
        }

        candidates.AddRange(archive.Fields(documentId)
            .Where(f => f.FieldDefinitionId is { } definition && definition != Guid.Empty)
            .Select(f => (f.FieldDefinitionId!.Value, f.Name)));
        var match = candidates.FirstOrDefault(c => string.Equals(c.Name, field.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match.Id != Guid.Empty)
        {
            return match.Id;
        }

        var available = candidates.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
        throw new CliException(
            $"Field '{field}' is not on this document's mask. "
            + (available.Count == 0 ? "The offline copy carries no fields for this document." : $"Available: {string.Join(", ", available)}."));
    }
}
