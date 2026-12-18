namespace Alcifra.Presentation;

/// <summary>
/// A version's comment may be a SYSTEM COMMENT — stored as a token and translated for each reader (owner decisions
/// 2026-11-25, core #2471). The data holds the token; every surface that shows a comment resolves it through
/// <see cref="Resolve"/>, so a German reader sees the German sentence and an English reader the English one.
/// </summary>
/// <remarks>
/// <para>
/// A CLOSED LIST, deliberately — not a templating engine. The version-comment tokens are members of
/// <see cref="SystemText"/>'s one closed list (ADR 1213); only the comment tokens accepted here resolve, and anything
/// else — including a user's text that merely looks like one — renders literally.
/// </para>
/// <para>
/// The ESCAPE (owner's decision): a comment beginning with a DOUBLED opening brace is the user meaning the literal —
/// <c>{{documentversion.annotations-embedded}}</c> displays as <c>{documentversion.annotations-embedded}</c>, and only
/// the doubled brace is affected. Without it a person quoting a token back could never write it.
/// </para>
/// </remarks>
public static class VersionComments
{
    /// <summary>The comment an "Embed annotations" bake files: the marks drawn into the page as flat content.</summary>
    public const string AnnotationsEmbeddedToken = SystemText.AnnotationsEmbeddedComment;

    /// <summary>The comment a SIGNING closure files — the same bake, but the version closes a signing session (#2454's
    /// gate), which the comment distinguishes for the history's reader.</summary>
    public const string SignaturesCompletedToken = SystemText.SignaturesCompletedComment;

    /// <summary>The note a CORRECTED issuing date leaves on the version (#2472): its date (or time) was changed after
    /// filing, and the versions surfaces say so beside the uploader's own comment — which is why it has a column of
    /// its own (<c>DocumentVersion.SystemComment</c>) rather than overwriting it (ADR 1110).</summary>
    public const string DateCorrectedToken = SystemText.DateCorrectedComment;

    // The comment tokens this surface accepts: the version-comment members of the one closed list in SystemText.
    private static readonly IReadOnlySet<string> CommentTokens = new HashSet<string>(StringComparer.Ordinal)
    {
        AnnotationsEmbeddedToken,
        SignaturesCompletedToken,
        DateCorrectedToken,
    };

    /// <summary>
    /// The reader-facing text for a version comment whose KIND the wire carries (ADR 0545/0964): a machine kind
    /// (searchable-PDF conversion, re-seal) has no stored text and reads as its localized sentence; anything else
    /// resolves the stored text through <see cref="Resolve"/>. One mapping for every surface — the web's chat pane and
    /// the desktop's carried this same switch twice before (#2481).
    /// </summary>
    /// <returns>Null when there is nothing to show (no text, no kind).</returns>
    public static string? Display(string? comment, int? kind, Func<string, string> translate) => kind switch
    {
        1 => SystemText.Resolve(SystemText.SearchablePdfGeneratedComment, null, translate),
        2 => SystemText.Resolve(SystemText.ResealedAfterAccessChangeComment, null, translate),
        _ => Resolve(comment, translate) is { } resolved && !string.IsNullOrWhiteSpace(resolved) ? resolved : null,
    };

    /// <summary>Whether the comment is one of the listed tokens (ignoring the escape).</summary>
    public static bool IsSystemComment(string? comment) =>
        comment is not null && CommentTokens.Contains(comment.Trim());

    /// <summary>
    /// The comment as the READER should see it: a listed token becomes its sentence in the reader's language (through
    /// the caller's translate), a doubled opening brace loses one brace and stays literal, and plain user text is
    /// returned untouched.
    /// </summary>
    /// <param name="comment">The stored comment; null or blank returns as it is.</param>
    /// <param name="translate">The client's localization lookup (<c>Strings.Get</c>).</param>
    public static string? Resolve(string? comment, Func<string, string> translate)
    {
        if (string.IsNullOrWhiteSpace(comment))
        {
            return comment;
        }

        var trimmed = comment.Trim();
        if (trimmed.StartsWith("{{", StringComparison.Ordinal))
        {
            // The escape: the user meant the literal. One brace goes from each end the user doubled — {{token}} reads
            // as {token} — and nothing resolves.
            var escaped = trimmed[1..];
            if (escaped.EndsWith("}}", StringComparison.Ordinal))
            {
                escaped = escaped[..^1];
            }

            return comment.Length == trimmed.Length ? escaped : comment.Replace(trimmed, escaped, StringComparison.Ordinal);
        }

        return CommentTokens.Contains(trimmed) ? SystemText.Resolve(trimmed, null, translate) ?? comment : comment;
    }
}
