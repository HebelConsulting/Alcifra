using Alcifra.Domain.Documents;

namespace Alcifra.Api.Documents;

/// <summary>
/// The offline export's annotation and document-label-tag rows (ADRs 1215, 1230): extracted from
/// <see cref="RepositoryExporter"/> so the write-back base fields (text style, updated time, concurrency token and
/// label tags) are built in one named place without growing the exporter past its ceiling.
/// </summary>
internal static class OfflineExportRows
{
    public static List<object> Annotations(IEnumerable<DocumentAnnotation> annotations) =>
        [.. annotations.Select(a => (object)new
        {
            id = a.Id,
            documentId = a.DocumentId,
            documentVersionId = a.DocumentVersionId,
            pageIndex = a.PageIndex,
            kind = (int)a.Kind,
            positionX = a.PositionX,
            positionY = a.PositionY,
            width = a.Width,
            height = a.Height,
            points = a.Points,
            text = a.Text,
            color = a.Color,
            textStyle = a.TextStyle is null ? null : new
            {
                fontFamily = a.TextStyle.FontFamily,
                fontSizePx = a.TextStyle.FontSizePx,
                sizeBasis = (int?)a.TextStyle.SizeBasis,
                bold = (bool?)a.TextStyle.Bold,
                italic = (bool?)a.TextStyle.Italic,
                underline = (bool?)a.TextStyle.Underline,
                strikethrough = (bool?)a.TextStyle.Strikethrough,
            },
            updatedAt = a.UpdatedAt,
            etag = a.ConcurrencyToken.ToString(),
            createdByUserId = a.CreatedByUserId,
            createdByServiceAccountId = a.CreatedByServiceAccountId,
            createdAt = a.CreatedAt,
        })];

    public static List<object> DocumentTags(IEnumerable<DocumentTag> tags) =>
        [.. tags.OrderBy(t => t.DocumentId).ThenBy(t => t.Tag, StringComparer.Ordinal)
            .Select(t => (object)new
            {
                documentId = t.DocumentId,
                tag = t.Tag,
            })];
}
