using System.Globalization;

namespace Alcifra.Api.Http;

/// <summary>
/// Parses a single HTTP <c>Range: bytes=…</c> header against an object's total length — one parser for every
/// range-serving door (WebDAV reads, the at-rest token door, the strict-tier envelope door).
/// </summary>
/// <remarks>
/// Only the FIRST range of a header is honoured; a malformed or unsatisfiable range is <c>Ok = false</c> and
/// the caller answers 416 with <see cref="Unsatisfiable"/> rather than silently ignoring the header.
/// </remarks>
public static class ByteRange
{
    /// <summary>
    /// Parses <paramref name="header"/> against <paramref name="size"/> bytes. <c>Present</c> is false when there
    /// is no bytes-range header (serve the whole object); <c>Ok</c> is false when the header names no satisfiable
    /// range (answer 416).
    /// </summary>
    public static (bool Present, bool Ok, long From, long To) Parse(string? header, long size)
    {
        if (string.IsNullOrEmpty(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return (false, false, 0, 0);
        }

        var spec = header["bytes=".Length..].Split(',')[0].Trim(); // first range only
        var dash = spec.IndexOf('-');
        if (dash < 0 || size <= 0)
        {
            return (true, false, 0, 0);
        }

        var startStr = spec[..dash];
        var endStr = spec[(dash + 1)..];
        long from, to;
        if (startStr.Length == 0)
        {
            if (!long.TryParse(endStr, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0)
            {
                return (true, false, 0, 0);
            }

            from = Math.Max(0, size - suffix);
            to = size - 1;
        }
        else
        {
            if (!long.TryParse(startStr, NumberStyles.None, CultureInfo.InvariantCulture, out from))
            {
                return (true, false, 0, 0);
            }

            to = endStr.Length == 0
                ? size - 1
                : long.TryParse(endStr, NumberStyles.None, CultureInfo.InvariantCulture, out var end) ? end : -1;
            if (to < 0)
            {
                return (true, false, 0, 0);
            }
        }

        to = Math.Min(to, size - 1);
        return from > to || from >= size ? (true, false, 0, 0) : (true, true, from, to);
    }

    /// <summary>The <c>Content-Range</c> header of a 206 answer.</summary>
    public static string ContentRange(long from, long to, long size) => $"bytes {from}-{to}/{size}";

    /// <summary>The <c>Content-Range</c> header of a 416 answer.</summary>
    public static string Unsatisfiable(long size) => $"bytes */{size}";
}
