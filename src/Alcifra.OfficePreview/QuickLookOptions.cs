namespace Alcifra.OfficePreview;

/// <summary>
/// The bounds an untrusted document is parsed and laid out within (ADR 1269 §3): decompressed size, XML size and
/// part count (zip bombs), image bytes and count, pages/sheets/slides, table dimensions and cells. Reaching a page,
/// slide, sheet-row or image cap stops with <see cref="QuickLookDocument.Truncated"/>; a file over a hard limit
/// yields no preview at all.
/// </summary>
public sealed class QuickLookOptions
{
    public static QuickLookOptions Default { get; } = new();

    /// <summary>Largest input accepted at all.</summary>
    public long MaxInputBytes { get; init; } = 32 * 1024 * 1024;

    /// <summary>Sum of every zip entry's uncompressed size (zip-bomb bound).</summary>
    public long MaxUncompressedBytes { get; init; } = 256 * 1024 * 1024;

    /// <summary>Largest single XML part, in bytes.</summary>
    public long MaxXmlBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>Largest characters an XML reader will read from one part.</summary>
    public long MaxXmlCharacters { get; init; } = 64 * 1024 * 1024;

    /// <summary>Largest number of zip entries.</summary>
    public int MaxEntries { get; init; } = 5000;

    /// <summary>Most pages, sheets-bands or slides laid out.</summary>
    public int MaxPages { get; init; } = 100;

    /// <summary>Largest embedded image copied into the model.</summary>
    public int MaxImageBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>Most embedded images copied into the model; further pictures are drawn as empty boxes.</summary>
    public int MaxImages { get; init; } = 40;

    /// <summary>Most rows read from one spreadsheet.</summary>
    public int MaxSheetRows { get; init; } = 5000;

    /// <summary>Most columns read from one spreadsheet.</summary>
    public int MaxSheetColumns { get; init; } = 200;

    /// <summary>Most cells read across a workbook.</summary>
    public int MaxCells { get; init; } = 200_000;
}

/// <summary>An internal hard-limit breach: the file yields no quick look rather than a partial guess.</summary>
internal sealed class QuickLookLimitException(string message) : Exception(message);
