using Alcifra.ApiClient.Offline;
using Alcifra.Domain.Documents;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Builds the server-current conflict snapshots an offline sync entry returns (ADR 1230 slices 3–5), split from
/// <see cref="OfflineSyncItemApplier"/> so the applier's operation rules stay under the file ceiling.
/// </summary>
internal static class OfflineSyncConflictState
{
    public static OfflineSyncConflict Duplicate(
        Guid? documentId, IReadOnlyList<(Guid Id, string Name)> candidates) => new()
        {
            Kind = "content",
            EntityId = documentId,
            Duplicates =
            [
                .. candidates.Select(c => new OfflineSyncDuplicateCandidate
                {
                    Id = c.Id,
                    Name = c.Name,
                    Href = $"/api/documents/{c.Id}",
                }),
            ],
        };

    public static OfflineSyncConflict Version(Guid documentId, string name, DocumentVersion? current) => new()
    {
        Kind = "version",
        EntityId = documentId,
        Name = name,
        VersionId = current?.Id,
        VersionNumber = current?.VersionNumber,
        Sha256 = current?.Sha256Hash,
        Present = current is not null,
    };

    public static OfflineSyncConflict Document(
        Guid documentId, string name, Guid? parentId, Guid token, bool present) => new()
        {
            Kind = "document",
            EntityId = documentId,
            Name = name,
            ParentId = parentId,
            DocumentEtag = Quote(token),
            Present = present,
        };

    public static OfflineSyncConflict Annotation(DocumentAnnotation annotation) => new()
    {
        Kind = "annotation",
        EntityId = annotation.Id,
        AnnotationId = annotation.Id,
        MarkupKind = (int)annotation.Kind,
        PageIndex = annotation.PageIndex,
        PositionX = annotation.PositionX,
        PositionY = annotation.PositionY,
        Width = annotation.Width,
        Height = annotation.Height,
        Points = annotation.Points,
        Text = annotation.Text,
        Color = annotation.Color,
        TextStyle = StyleOf(annotation.TextStyle),
        Etag = annotation.ConcurrencyToken.ToString(),
        UpdatedAt = annotation.UpdatedAt,
        Present = true,
    };

    public static string AnnotationFingerprint(DocumentAnnotation annotation) =>
        OfflineSyncFingerprint.Annotation(annotation.PageIndex, (int)annotation.Kind, annotation.PositionX, annotation.PositionY,
            annotation.Width, annotation.Height, annotation.Points, annotation.Text, annotation.Color, StyleOf(annotation.TextStyle));

    private static string Quote(Guid token) => $"\"{token}\"";

    private static AnnotationTextStylePayload? StyleOf(AnnotationTextStyle? style) =>
        style is null
            ? null
            : new AnnotationTextStylePayload(style.FontFamily, style.FontSizePx, (int?)style.SizeBasis,
                style.Bold, style.Italic, style.Underline, style.Strikethrough);
}
