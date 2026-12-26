using Alcifra.DesktopClient.Services;
namespace Alcifra.DesktopClient.ViewModels;

// A row in the Search tab's results list — see ADR "Metadata search (first slice)". ParentId is the item's
// home folder (null = a repository root); opening navigates to it in the Repositories workbench.
public sealed class SearchResultViewModel
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    /// <summary>The hit's stable personal kind, when it is a provisioned personal-space item (ADR 1266, #2012).</summary>
    public string? PersonalKind { get; init; }

    /// <summary>The hit's name for a person: the localized label for a known personal kind, else the stored name.</summary>
    public string DisplayName => Alcifra.Localization.PersonalKinds.Label(PersonalKind, Name);

    public required bool IsFolder { get; init; }

    public required Guid? ParentId { get; init; }

    /// <summary>The hit's advertised addresses (`self`, `versions`, `parent`) — opening follows these (#443).</summary>
    public LinkMap? Links { get; init; }

    public required string Path { get; init; }

    /// <summary>The display path as its segments, each with its personal kind (ADR 1266, #2012); null from an older server.</summary>
    public IReadOnlyList<Alcifra.ApiClient.SearchClient.SearchPathPart>? PathParts { get; init; }

    /// <summary>The hit's display path with every segment localized, falling back to the server's stored path.</summary>
    public string DisplayPath => Alcifra.Localization.PersonalKinds.PathLabel(
        Alcifra.Localization.Strings.Get("TabRepositories"),
        (PathParts ?? []).Select(part => (part.Name, part.PersonalKind)),
        Path);

    // A snippet with the matched terms wrapped in <em>…</em> (ADR "Search result highlighting"), or "" when
    // nothing textual matched. Rendered into bold runs by the InlineHighlighter attached property.
    public string Highlight { get; init; } = string.Empty;

    // The `versions` address this hit advertised, or null for a folder (which has nothing to preview). Carried
    // on the row so previewing follows what the listing handed over rather than re-resolving the document
    // (#462, ADRs 0543/0555/0557).
    public string? VersionsHref { get; init; }

    /// <summary>The mask's icon token as the hit carried it, or null for the generic glyph.</summary>
    public string? MaskIconToken { get; init; }

    // The same glyph the row wears in the tree and the list pane — a hit that looks different from the object
    // it points at reads as a different object.
    public string IconValue =>
        Services.MaskIcon.For(MaskIconToken) ?? (IsFolder ? "mdi-folder" : "mdi-file-document-outline");
}
