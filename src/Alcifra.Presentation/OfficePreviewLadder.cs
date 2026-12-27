namespace Alcifra.Presentation;

/// <summary>Which renderer drew a preview (ADR 1269 §1): the attribution badge names the source.</summary>
public enum OfficePreviewSource
{
    /// <summary>Nothing drawn yet, or the preview is the original file itself (no attribution badge).</summary>
    None,

    /// <summary>The server's converted rendition (Gotenberg): "Converted preview".</summary>
    Server,

    /// <summary>The locally installed office suite on this computer: "Previewed by your office suite".</summary>
    InstalledSuite,

    /// <summary>The shared quick-look library: "Quick look".</summary>
    QuickLook,
}

/// <summary>
/// The preview ladder shared by the desktop and the phone (ADR 1269 §1), so the two cannot drift: which renderer
/// to try, in which order, for an office/OpenDocument document.
/// <list type="bullet">
/// <item>Desktop: the locally installed office suite (when found and the content is not sealed) → the server
/// rendition → the quick-look library → "No preview — Open with…".</item>
/// <item>Phone: the server rendition (an offline sidecar counts as this) → the quick-look library → "No preview".</item>
/// <item>Web is unchanged: the server rendition only.</item>
/// </list>
/// A step that cannot or does not answer falls through to the next; only the last state is "No preview".
/// </summary>
public static class OfficePreviewLadder
{
    // Office / OpenDocument formats, plus the legacy binary formats and RTF the installed suite opens (ADR 1269
    // §2 coverage bonus) and CSV, which rides the spreadsheet family.
    private static readonly HashSet<string> OfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".doc", ".xls", ".ppt", ".rtf", ".csv",
    };

    // Quick look covers the OOXML and ODF families and CSV; the legacy binary formats and RTF are suite/server only.
    private static readonly HashSet<string> QuickLookExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".csv",
    };

    /// <summary>Whether this extension is an office/OpenDocument format (including legacy and RTF) the ladder governs.</summary>
    public static bool IsOffice(string? fileExtension) => Match(OfficeExtensions, fileExtension);

    /// <summary>Whether the locally installed office suite can convert this extension.</summary>
    public static bool InstalledSuiteSupports(string? fileExtension) => IsOffice(fileExtension);

    /// <summary>Whether the quick-look library renders this extension.</summary>
    public static bool QuickLookSupports(string? fileExtension) => Match(QuickLookExtensions, fileExtension);

    /// <summary>
    /// The renderers to try, in order. An installed suite is offered first on the desktop when one was found; the
    /// server rendition is always in the ladder (it is the phone's first), and quick look is the fallback.
    /// </summary>
    public static IReadOnlyList<OfficePreviewSource> Order(bool desktop, bool installedSuiteFound) =>
        desktop && installedSuiteFound
            ? [OfficePreviewSource.InstalledSuite, OfficePreviewSource.Server, OfficePreviewSource.QuickLook]
            : [OfficePreviewSource.Server, OfficePreviewSource.QuickLook];

    /// <summary>
    /// Sealed content never goes to the installed suite (ADR 1269 §1): conversion needs a plaintext file on disk,
    /// and sealed content stays in memory, per read (ADR 0931). Sealed documents use the server rendition or quick look.
    /// </summary>
    public static bool AllowsInstalledSuite(bool contentSealed) => !contentSealed;

    /// <summary>
    /// Whether a server preview answer can be shown by the ladder. For an office extension a non-converted answer
    /// is the original bytes (the conversion failed or is not configured): the client must not rasterise it and
    /// continues down the ladder instead.
    /// </summary>
    public static bool IsUsableServerRendition(bool previewConverted, string? fileExtension) =>
        !IsOffice(fileExtension) || previewConverted;

    private static bool Match(HashSet<string> set, string? fileExtension)
    {
        if (string.IsNullOrWhiteSpace(fileExtension))
        {
            return false;
        }

        var value = fileExtension.Trim();
        return set.Contains(value.StartsWith('.') ? value : $".{value}");
    }
}
