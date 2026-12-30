using System.Globalization;

namespace Alcifra.Presentation;

/// <summary>
/// A byte count as a person reads it, formatted identically wherever a document's size is shown.
/// </summary>
/// <remarks>
/// Shared by every surface that shows a size — the clients' list and intray rows, the index-data pane, the
/// tenant storage line, the offline-cache dialogs and IMAP — because two copies of a rounding rule is exactly how
/// "1.2 MB" on one surface becomes "1.18 MB" on the other, which is a disagreement a reader cannot explain and
/// nobody would think to test.
///
/// Invariant culture on purpose: the label beside it is translated, the number is not. A decimal comma here
/// would also land inside a MIME header value, which is not a place to discover a locale.
/// </remarks>
public static class HumanFileSize
{
    /// <summary>A size the row does not carry renders empty rather than as a zero.</summary>
    public static string Format(long? bytes) => bytes is { } size ? Format(size) : string.Empty;

    public static string Format(long bytes) => bytes switch
    {
        < 1024 => bytes == 1
            ? "1 Byte"
            : string.Create(CultureInfo.InvariantCulture, $"{bytes} Bytes"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        < 1024L * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
        < 1024L * 1024 * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):0.#} GB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024 * 1024):0.#} TB"),
    };
}
