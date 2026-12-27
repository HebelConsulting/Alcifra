namespace Alcifra.Presentation;

/// <summary>
/// Which version content annotations can be applied to natively (ADR 1268): an overlay mark — note, highlight,
/// shape, drawing, signature — is offered only where it sits on the document's own page geometry, i.e. PDF originals
/// and raster image originals (a multi-page TIFF's pages are the image's own pages). A server-converted preview —
/// office and OpenDocument documents, mail, markdown, HTML, CSV, pretty-printed structured data — and plain text are
/// never natively annotatable: their pages are a rendition, and the mark would live in one conversion's coordinates.
/// Answered here once so the server, the offline responder and the offline edit session cannot disagree.
/// </summary>
public static class NativeAnnotations
{
    // PDF plus the raster image formats the server classifies as images (DocumentTextLayoutService.ImageExtensions).
    private static readonly HashSet<string> NativeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff", ".webp",
    };

    /// <summary>Whether a version whose original file carries this extension (.pdf, .png, …) is natively annotatable.</summary>
    public static bool AppliesToExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var value = extension.Trim();
        return NativeExtensions.Contains(value.StartsWith('.') ? value : $".{value}");
    }

    /// <summary>Whether the version stored at this object key is natively annotatable — by the key's own extension.</summary>
    public static bool AppliesToObjectKey(string? objectKey) =>
        AppliesToExtension(string.IsNullOrWhiteSpace(objectKey) ? null : Path.GetExtension(objectKey));
}
