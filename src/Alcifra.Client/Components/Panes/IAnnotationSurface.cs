namespace Alcifra.Client.Components.Panes;

/// <summary>
/// What an annotation editor needs from the preview it draws on — implemented by <see cref="PreviewPane"/>.
/// </summary>
/// <remarks>
/// The mirror of <see cref="IPreviewAnnotationHost"/>. That one carries gestures OUT of the pane, because the
/// pane owns the JS host and therefore the callbacks but cannot act on a document's annotations; this one
/// carries the resulting marker state back IN, because only the pane can reach preview.js. Two interfaces
/// rather than a mutual concrete reference: the editor is a service and the pane is a component, and a service
/// that names a component is a dependency pointing the wrong way.
/// </remarks>
public interface IAnnotationSurface
{
    /// <summary>Whether a preview has actually rendered pages — there is nothing to draw markers on otherwise.</summary>
    bool HasPages { get; }

    /// <summary>Replaces the drawn markers wholesale with this set (empty hides them).</summary>
    Task SetAnnotationsAsync(object markers);

    /// <summary>Arms or disarms "click the page to place a note".</summary>
    Task SetAddModeAsync(bool on);

    /// <summary>Sets the active drawing tool: 0 none, 1 highlight, 2 rectangle, 3 arrow.</summary>
    Task SetDrawModeAsync(int kind);

    /// <summary>
    /// The open drawing session's strokes (#2453, ADR 1107) on its page, in its colour — painted under the stroke
    /// being drawn now; an empty list clears them.
    /// </summary>
    Task SetSessionAsync(int page, IReadOnlyList<IReadOnlyList<(double X, double Y)>> strokes, string colour);

    /// <summary>
    /// Re-renders the preview from a fresh preview address (#2453): after the completion gate files a baked version,
    /// the pane must show the NEW current version's page, not the one the marks lived on.
    /// </summary>
    Task ReloadAsync(string previewUrl, string? textLayoutUrl);

    /// <summary>
    /// The document this pane shows gained a VERSION on the server (the completion gate filed the baked one): the
    /// shell re-reads what it derives from the document — the ROW, whose <c>versionCount</c> gates
    /// Versions…/Compare, and the details — because a mutation refreshes the row and its actions, not just the
    /// details (the standing principle, CLAUDE.md, #2527). The pane cannot do it itself: it does not know what is
    /// selected, and should not.
    /// </summary>
    Task DocumentChangedAsync();

    /// <summary>
    /// Outlines exactly these markers as selected. Toggles the outline on the EXISTING elements rather than
    /// rebuilding them, which is what keeps double-click-to-edit working.
    /// </summary>
    Task SetSelectionAsync(string[] ids);
}
