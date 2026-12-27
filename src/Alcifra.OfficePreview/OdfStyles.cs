using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

internal sealed class OdfStyle
{
    public string Family { get; set; } = string.Empty;
    public string? Parent { get; set; }
    public bool? Bold { get; set; }
    public bool? Italic { get; set; }
    public bool? Underline { get; set; }
    public bool? Strike { get; set; }
    public double? FontSize { get; set; }
    public string? Color { get; set; }
    public string? TextBackground { get; set; }
    public QuickLookAlignment? Alignment { get; set; }
    public double? MarginLeft { get; set; }
    public bool? Wrap { get; set; }
    public string? Fill { get; set; }
    public string? Stroke { get; set; }
    public double? StrokeWidth { get; set; }
    public double? ColumnWidth { get; set; }
    public double? RowHeight { get; set; }
    public bool? BreakBefore { get; set; }
}

internal sealed class OdfResolved
{
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public bool Strike { get; set; }
    public double? FontSize { get; set; }
    public string? Color { get; set; }
    public string? TextBackground { get; set; }
    public QuickLookAlignment? Alignment { get; set; }
    public double? MarginLeft { get; set; }
    public bool Wrap { get; set; } = true;
    public string? Fill { get; set; }
    public string? Stroke { get; set; }
    public double? StrokeWidth { get; set; }
    public double? ColumnWidth { get; set; }
    public double? RowHeight { get; set; }
    public bool BreakBefore { get; set; }
}

/// <summary>The style sheets of an OpenDocument package (content.xml + styles.xml): the common paragraph, text,
/// table-cell, column, row and graphic properties, resolved through their parent-style chain.</summary>
internal sealed partial class OdfStyleSet
{
    private readonly Dictionary<string, OdfStyle> _styles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OdfResolved> _resolved = new(StringComparer.OrdinalIgnoreCase);

    public static OdfStyleSet Load(QuickLookPackage package)
    {
        var set = new OdfStyleSet();
        foreach (var part in new[] { "content.xml", "styles.xml" })
        {
            if (package.ReadXml(part)?.Root is not { } root)
            {
                continue;
            }

            foreach (var style in root.All("style"))
            {
                if (style.AttributeValue("name") is { Length: > 0 } name)
                {
                    set._styles[name] = Read(style);
                }
            }

            foreach (var style in root.All("default-style"))
            {
                var family = style.AttributeValue("family") ?? "paragraph";
                var read = Read(style);
                set._styles[$"default:{family}"] = read;
            }
        }

        return set;
    }

    public OdfResolved Resolve(string? name)
    {
        if (string.IsNullOrEmpty(name) || !_styles.TryGetValue(name, out var style))
        {
            return new OdfResolved();
        }

        if (_resolved.TryGetValue(name, out var cached))
        {
            return cached;
        }

        // Walk child → parent (named parent-style-name, then the family's default style), guarding against a cycle.
        var chain = new List<OdfStyle>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = style;
        while (current is not null && chain.Count < 32)
        {
            chain.Add(current);
            if (current.Parent is { Length: > 0 } parent && _styles.TryGetValue(parent, out var next) && seen.Add("style:" + parent))
            {
                current = next;
                continue;
            }

            if (current.Family is { Length: > 0 } family && _styles.TryGetValue($"default:{family}", out var fallback) && seen.Add("default:" + family))
            {
                current = fallback;
                continue;
            }

            break;
        }

        var merged = new OdfResolved();
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var item = chain[i];
            merged.Bold = item.Bold ?? merged.Bold;
            merged.Italic = item.Italic ?? merged.Italic;
            merged.Underline = item.Underline ?? merged.Underline;
            merged.Strike = item.Strike ?? merged.Strike;
            merged.FontSize = item.FontSize ?? merged.FontSize;
            merged.Color = item.Color ?? merged.Color;
            merged.TextBackground = item.TextBackground ?? merged.TextBackground;
            merged.Alignment = item.Alignment ?? merged.Alignment;
            merged.MarginLeft = item.MarginLeft ?? merged.MarginLeft;
            merged.Wrap = item.Wrap ?? merged.Wrap;
            merged.Fill = item.Fill ?? merged.Fill;
            merged.Stroke = item.Stroke ?? merged.Stroke;
            merged.StrokeWidth = item.StrokeWidth ?? merged.StrokeWidth;
            merged.ColumnWidth = item.ColumnWidth ?? merged.ColumnWidth;
            merged.RowHeight = item.RowHeight ?? merged.RowHeight;
            merged.BreakBefore = item.BreakBefore ?? merged.BreakBefore;
        }

        _resolved[name] = merged;
        return merged;
    }

    private static OdfStyle Read(XElement element)
    {
        var style = new OdfStyle
        {
            Family = element.AttributeValue("family") ?? string.Empty,
            Parent = element.AttributeValue("parent-style-name"),
        };

        if (element.Child("text-properties") is { } text)
        {
            style.Bold = text.AttributeValue("font-weight") switch { "bold" => true, "normal" => false, _ => null };
            style.Italic = text.AttributeValue("font-style") switch { "italic" or "oblique" => true, "normal" => false, _ => null };
            style.Underline = text.AttributeValue("text-underline-style") switch { "none" => false, null => null, _ => true };
            style.Strike = text.AttributeValue("text-line-through-style") switch { "none" => false, null => null, _ => true };
            style.FontSize = Length(text.AttributeValue("font-size"));
            style.Color = Color(text.AttributeValue("color"));
            style.TextBackground = Color(text.AttributeValue("background-color"));
        }

        if (element.Child("paragraph-properties") is { } paragraph)
        {
            style.Alignment = paragraph.AttributeValue("text-align") switch
            {
                "center" => QuickLookAlignment.Center,
                "end" or "right" => QuickLookAlignment.Right,
                "start" or "left" => QuickLookAlignment.Left,
                _ => null,
            };
            style.MarginLeft = Length(paragraph.AttributeValue("margin-left"));
            style.Wrap = paragraph.AttributeValue("wrap-option") switch { "no-wrap" => false, "wrap" => true, _ => null };
            style.BreakBefore = paragraph.AttributeValue("break-before") switch { "page" => true, "auto" => false, _ => null };
        }

        if (element.Child("table-cell-properties") is { } cell)
        {
            style.Fill = Color(cell.AttributeValue("background-color"));
        }

        if (element.Child("table-column-properties") is { } column)
        {
            style.ColumnWidth = Length(column.AttributeValue("column-width"));
        }

        if (element.Child("table-row-properties") is { } row)
        {
            style.RowHeight = Length(row.AttributeValue("row-height"));
        }

        if (element.Child("graphic-properties") is { } graphic)
        {
            switch (graphic.AttributeValue("fill"))
            {
                case "solid":
                    style.Fill = Color(graphic.AttributeValue("fill-color")) ?? style.Fill;
                    break;
                case "none":
                    style.Fill = null;
                    break;
            }

            switch (graphic.AttributeValue("stroke"))
            {
                case "solid":
                    style.Stroke = Color(graphic.AttributeValue("stroke-color")) ?? "#000000";
                    style.StrokeWidth = Length(graphic.AttributeValue("stroke-width")) ?? 1;
                    break;
                case "none":
                    style.Stroke = null;
                    style.StrokeWidth = 0;
                    break;
            }
        }

        return style;
    }

    public static string? Color(string? value) => QuickLookColor.FromArgb(value) ?? QuickLookColor.FromName(value);

    public static double? Length(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = LengthPattern().Match(value.Trim());
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        return match.Groups[2].Value switch
        {
            "cm" => number * 28.3465,
            "mm" => number * 2.83465,
            "in" => number * 72,
            "pc" => number * 12,
            "px" => number * 0.75,
            _ => number,
        };
    }

    [GeneratedRegex(@"^(-?[0-9]*\.?[0-9]+)(pt|cm|mm|in|pc|px)?$")]
    private static partial Regex LengthPattern();
}
