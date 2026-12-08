namespace Alcifra.Api.Errors.Exceptions.OfflineArchives;

/// <summary>
/// The archive's <c>filter</c> does not parse (#2633): the shared grammar names what is wrong — an unknown field, a
/// wrong operator for its kind, an unparseable date, a nesting beyond the cap — and the caller fixes the text rather
/// than receiving an archive that quietly carried everything.
/// </summary>
public sealed class ArchiveFilterInvalidException(string problem) : OfflineArchiveException(
    "ARCHIVE_FILTER_INVALID", StatusCodes.Status400BadRequest, $"The archive filter is not valid: {problem}");
