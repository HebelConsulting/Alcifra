namespace Alcifra.OfficePreview;

/// <summary>Colour normalisation for the readers: "#RRGGBB" from OOXML ARGB/ODF hex and small name tables.</summary>
internal static class QuickLookColor
{
    public static string? FromArgb(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (text.StartsWith('#'))
        {
            text = text[1..];
        }

        if (text.Length == 8)
        {
            text = text[2..];
        }

        if (text.Length != 6 || !text.All(Uri.IsHexDigit))
        {
            return null;
        }

        return "#" + text.ToUpperInvariant();
    }

    public static string? FromName(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "yellow" => "#FFFF00",
        "green" => "#00FF00",
        "cyan" => "#00FFFF",
        "magenta" => "#FF00FF",
        "blue" => "#0000FF",
        "red" => "#FF0000",
        "darkblue" => "#000080",
        "darkcyan" => "#008080",
        "darkgreen" => "#008000",
        "darkmagenta" => "#800080",
        "darkred" => "#800000",
        "darkyellow" => "#808000",
        "darkgray" or "darkgrey" => "#808080",
        "lightgray" or "lightgrey" => "#D3D3D3",
        "black" => "#000000",
        "white" => "#FFFFFF",
        _ => null,
    };
}
