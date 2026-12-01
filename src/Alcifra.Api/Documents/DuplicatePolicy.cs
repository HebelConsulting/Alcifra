namespace Alcifra.Api.Documents;

/// <summary>
/// What a finalize asks about duplicates (core #2476). Since the owner's decision of 2026-12-01 (ADR 1118, which
/// supersedes ADR 1109's opt-in), the check is ENFORCED BY DEFAULT: the arriving content is hashed against the
/// archive and the finalize is refused (409 <c>DUPLICATE_CONTENT</c>, with the candidates as data) unless
/// <see cref="Allow"/> carries the user's explicit "file anyway" — the decision every client's duplicate dialog
/// produces, and that a script states itself.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Requires"/> is accepted for wire familiarity and IGNORED: it was the opt-in marker of the per-request
/// era, and no path in the product ever sent it. Absent all flags now means enforce — the flip that closes the
/// "every already-shipped client files exactly as before" window.
/// </para>
/// <para>
/// A MEDIA-TYPE "v2" was the issue's other candidate and is not used: version lives in the media type and is
/// API-wide, and no shipped client pins one — every client sends plain <c>application/json</c>, which the
/// middleware resolves to the CURRENT version. A v2 would therefore flip every client at once and protect nobody.
/// </para>
/// </remarks>
public readonly record struct DuplicatePolicy(bool? Requires, bool? Allow)
{
    /// <summary>
    /// A machine path's policy: file duplicates without a question. Stated PER ENTRY POINT (ADR 1118) — intray
    /// ingest, modules, IMAP/LMTP import, core-generated documents (.ics/vCard/typed items), WebDAV writes — and
    /// nowhere else, because each use is a claim that nobody is at a dialog there.
    /// </summary>
    public static readonly DuplicatePolicy Exempt = new(Requires: null, Allow: true);
}
