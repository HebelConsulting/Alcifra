using System.Globalization;

namespace Alcifra.Presentation;

/// <summary>
/// A file size as the shared filter's <c>versionFileSize</c> grammar reads it (#2706): a non-negative number with an
/// optional <c>B</c>/<c>KB</c>/<c>MB</c>/<c>GB</c>/<c>TB</c> unit, any case, decimals allowed (<c>1.5 MB</c>). A bare number is
/// a byte count.
/// </summary>
/// <remarks>
/// The units are 1024-based, deliberately the convention the clients DISPLAY sizes with (<see cref="HumanFileSize"/>):
/// <c>versionFileSize &gt; 1 MB</c> must select what the tree shows as "1 MB" and up, or the same text
/// would mean two different things on one screen. One parser serves the grammar's validation, the shared evaluator
/// and the search-index clause, so the three cannot disagree about what <c>10 MB</c> is.
/// </remarks>
public static class DocumentSize
{
    /// <summary>Parses <paramref name="text"/> as a byte count; false for anything the grammar does not admit.</summary>
    public static bool TryParse(string text, out long bytes)
    {
        bytes = 0;
        var numberEnd = 0;
        while (numberEnd < text.Length && (char.IsAsciiDigit(text[numberEnd]) || text[numberEnd] == '.'))
        {
            numberEnd++;
        }

        var unit = text[numberEnd..].Trim();
        if (numberEnd == 0
            || !decimal.TryParse(text[..numberEnd], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
        {
            return false;
        }

        var multiplier = unit.ToUpperInvariant() switch
        {
            "" or "B" => 1m,
            "KB" => 1024m,
            "MB" => 1024m * 1024,
            "GB" => 1024m * 1024 * 1024,
            "TB" => 1024m * 1024 * 1024 * 1024,
            _ => 0m,
        };
        if (multiplier == 0m || amount * multiplier > long.MaxValue)
        {
            return false;
        }

        bytes = (long)decimal.Round(amount * multiplier, 0, MidpointRounding.AwayFromZero);
        return true;
    }
}
