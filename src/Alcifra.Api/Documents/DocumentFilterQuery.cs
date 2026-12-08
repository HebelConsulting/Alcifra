using Alcifra.Presentation;

namespace Alcifra.Api.Documents;

/// <summary>
/// The <c>filter</c> query parameter, parsed through the ONE shared grammar (#2633, #2674) — the same parser the
/// clients validate with, so a text the dialog accepted is a text the server accepts. Used by every export door: the
/// sealed archive, the plain offline export and the regular repository export.
/// </summary>
internal static class DocumentFilterQuery
{
    /// <exception cref="Errors.Exceptions.OfflineArchives.ArchiveFilterInvalidException">The text does not parse; the
    /// refusal names what is wrong rather than exporting something the caller did not select.</exception>
    public static DocumentFilterNode? Parse(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return null;
        }

        return DocumentFilterText.TryParse(filter, out var tree, out var problem)
            ? tree
            : throw new Errors.Exceptions.OfflineArchives.ArchiveFilterInvalidException(problem ?? "unparseable");
    }
}
