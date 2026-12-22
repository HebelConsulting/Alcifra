using System.ComponentModel;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>The document and version an annotation operation targets (ADR 1230, ADR 1246).</summary>
public abstract class OfflineAnnotationTargetSettings : OfflineSettings
{
    [CommandOption("--document <ID>")]
    [Description("The document the annotation belongs to.")]
    public required Guid Document { get; init; }

    [CommandOption("--version <ID>")]
    [Description("The document version the annotation is pinned to.")]
    public required Guid Version { get; init; }
}

/// <summary>The annotation geometry and text shared by add and update.</summary>
public abstract class OfflineAnnotationPayloadSettings : OfflineAnnotationTargetSettings
{
    [CommandOption("--page <INDEX>")]
    [Description("The zero-based page index.")]
    public int? Page { get; init; }

    [CommandOption("--kind <NUMBER>")]
    [Description("The annotation kind as the archive stores it (0 note, 1 highlight, 2 rectangle, …).")]
    public int? Kind { get; init; }

    [CommandOption("--position-x <NUMBER>")]
    [Description("The annotation's horizontal position, 0..1 of the page width.")]
    public double? X { get; init; }

    [CommandOption("--position-y <NUMBER>")]
    [Description("The annotation's vertical position, 0..1 of the page height.")]
    public double? Y { get; init; }

    [CommandOption("--width <NUMBER>")]
    [Description("The annotation's width, 0..1 of the page width (for shapes).")]
    public double? Width { get; init; }

    [CommandOption("--height <NUMBER>")]
    [Description("The annotation's height, 0..1 of the page height (for shapes).")]
    public double? Height { get; init; }

    [CommandOption("--points <POINTS>")]
    [Description("The ink/markup points, as the annotation format carries them.")]
    public string? Points { get; init; }

    [CommandOption("--text <TEXT>")]
    [Description("The note text; empty for an unlabelled shape.")]
    public string? Text { get; init; }

    [CommandOption("--color <COLOR>")]
    [Description("The annotation colour, e.g. #FFEB3B; defaults to #FFEB3B.")]
    public string? Color { get; init; }

    public override ValidationResult Validate() =>
        Page is null ? ValidationResult.Error("Give the annotation's --page <INDEX>.")
        : Kind is null ? ValidationResult.Error("Give the annotation's --kind <NUMBER>.")
        : X is null || Y is null ? ValidationResult.Error("Give the annotation's position with --position-x and --position-y.")
        : ValidationResult.Success();

    public AnnotationPayload Payload() => new(
        Page!.Value, Kind!.Value, X!.Value, Y!.Value, Width, Height, Points,
        Text ?? string.Empty, string.IsNullOrWhiteSpace(Color) ? "#FFEB3B" : Color.Trim());
}

public sealed class OfflineAnnotationAddSettings : OfflineAnnotationPayloadSettings
{
}

/// <summary>Records a new annotation on a version; prints its client-generated id (ADR 1230, ADR 1246).</summary>
public sealed class OfflineAnnotationAddCommand(ILogger<OfflineAnnotationAddCommand> logger)
    : OfflineSurface.Command<OfflineAnnotationAddSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineAnnotationAddSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var outcome = await editor.AddAnnotationAsync(settings.Document, settings.Version, settings.Payload(), cancellationToken: cancellationToken);
        var id = outcome.Changed.SingleOrDefault()?.Target.AnnotationId
            ?? throw new CliException("The offline journal did not record the annotation.");
        Logger.LogInformation("Recorded annotation {AnnotationId} on {Document} version {Version}.", id, settings.Document, settings.Version);
        OfflineSurface.WriteId(id);
        return ExitCodes.Success;
    }
}

public sealed class OfflineAnnotationUpdateSettings : OfflineAnnotationPayloadSettings
{
    [CommandOption("--annotation <ID>")]
    [Description("The annotation to replace.")]
    public required Guid Annotation { get; init; }
}

/// <summary>Records a replacement annotation on a version (ADR 1230, ADR 1246).</summary>
public sealed class OfflineAnnotationUpdateCommand(ILogger<OfflineAnnotationUpdateCommand> logger)
    : OfflineSurface.Command<OfflineAnnotationUpdateSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineAnnotationUpdateSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.UpdateAnnotationAsync(settings.Document, settings.Version, settings.Annotation, settings.Payload(), cancellationToken);
        Logger.LogInformation("Recorded annotation {AnnotationId} on {Document} version {Version} updated.", settings.Annotation, settings.Document, settings.Version);
        return ExitCodes.Success;
    }
}

public sealed class OfflineAnnotationDeleteSettings : OfflineAnnotationTargetSettings
{
    [CommandOption("--annotation <ID>")]
    [Description("The annotation to delete.")]
    public required Guid Annotation { get; init; }
}

/// <summary>Records the deletion of an annotation (ADR 1230, ADR 1246).</summary>
public sealed class OfflineAnnotationDeleteCommand(ILogger<OfflineAnnotationDeleteCommand> logger)
    : OfflineSurface.Command<OfflineAnnotationDeleteSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineAnnotationDeleteSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        await editor.DeleteAnnotationAsync(settings.Document, settings.Version, settings.Annotation, cancellationToken);
        Logger.LogInformation("Recorded deletion of annotation {AnnotationId} from {Document} version {Version}.", settings.Annotation, settings.Document, settings.Version);
        return ExitCodes.Success;
    }
}

public sealed class OfflineAnnotationEmbedSettings : OfflineAnnotationTargetSettings
{
    [CommandOption("--file <PATH>")]
    [Description("The plaintext PDF to flatten the marks into; defaults to the version's content in the offline copy.")]
    public string? File { get; init; }

    [CommandOption("--extension <EXT>")]
    [Description("The new version's file extension; defaults to .pdf (the flattened bytes are a PDF).")]
    public string? Extension { get; init; }

    [CommandOption("--comment <TEXT>")]
    [Description("The new version's comment.")]
    public string? Comment { get; init; }

    [CommandOption("--date <yyyy-MM-dd>")]
    [Description("The new version's document date.")]
    public string? Date { get; init; }

    [CommandOption("--time <HH:mm>")]
    [Description("The new version's document time (09:50, 9:50 or 0950).")]
    public string? Time { get; init; }

    public override ValidationResult Validate() =>
        File is { Length: > 0 } path && !System.IO.File.Exists(path) ? ValidationResult.Error($"No such file: {path}")
        : !OfflineSurface.IsValidDate(Date) ? ValidationResult.Error($"--date needs yyyy-MM-dd, not '{Date}'.")
        : !OfflineSurface.IsValidTime(Time) ? ValidationResult.Error($"--time needs a time such as 09:50 or 0950, not '{Time}'.")
        : ValidationResult.Success();
}

/// <summary>
/// Flattens a version's annotations (including ones recorded offline) into a new version through the shared embedding
/// flow (ADR 1106/1230); prints the proposed version id (ADR 1246).
/// </summary>
public sealed class OfflineAnnotationEmbedCommand(ILogger<OfflineAnnotationEmbedCommand> logger)
    : OfflineSurface.Command<OfflineAnnotationEmbedSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineAnnotationEmbedSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var editor = await OfflineSurface.OpenEditorAsync(workspace, cancellationToken);
        var snapshot = await editor.SnapshotAsync(cancellationToken);
        var archive = await OfflineArchive.OpenAsync(snapshot, cancellationToken);
        var version = archive.Versions(settings.Document).FirstOrDefault(v => v.Id == settings.Version)
            ?? throw new CliException($"Version {settings.Version:D} of document {settings.Document:D} is not in the offline copy.");
        var annotations = archive.Annotations(version.Id)
            .Select(a => new AnnotationsClient.AnnotationInfo(
                a.Id, a.PageIndex, a.Kind, a.PositionX, a.PositionY, a.Width, a.Height,
                a.Text, a.Color, a.Author, Etag: string.Empty, CanEdit: true, CanDelete: true, a.Points))
            .ToList();
        if (annotations.Count == 0)
        {
            throw new CliException($"Version {settings.Version:D} has no annotations to embed.");
        }

        var basePdf = settings.File is { Length: > 0 } file
            ? await OfflineSurface.ReadFileAsync(file, cancellationToken)
            : await snapshot.ReadAsync($"blobs/{version.Sha256}", cancellationToken)
                ?? throw new CliException("The version's content is not in the offline copy; pass the PDF with --file <path>.");
        var extension = string.IsNullOrWhiteSpace(settings.Extension) ? ".pdf" : settings.Extension;
        var outcome = await editor.EmbedAnnotationsAsync(
            settings.Document, basePdf, annotations, extension,
            OfflineSurface.ParseDate(settings.Date, "--date"), OfflineSurface.ParseTime(settings.Time, "--time"),
            settings.Comment, cancellationToken: cancellationToken);
        var entry = outcome.Changed.SingleOrDefault() ?? throw new CliException("The offline journal did not record the embedded version.");
        var id = entry.Target.VersionId ?? throw new CliException("The embedded version carries no id.");
        Logger.LogInformation("Recorded embedded version {VersionId} of {Document} version {SourceVersion} with {Count} annotation(s).",
            id, settings.Document, settings.Version, annotations.Count);
        OfflineSurface.WriteId(id);
        return ExitCodes.Success;
    }
}
