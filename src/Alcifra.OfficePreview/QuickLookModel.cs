using System.Text;

namespace Alcifra.OfficePreview;

/// <summary>Horizontal alignment of a laid-out text line within its box.</summary>
public enum QuickLookAlignment
{
    Left,
    Center,
    Right,
}

/// <summary>The character formatting of a text run (ADR 1269 §3). Sizes are points; colours are "#RRGGBB".</summary>
public sealed record QuickLookTextStyle(
    string? FontFamily,
    double FontSize,
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    bool Strikethrough = false,
    string? Color = null,
    string? Highlight = null);

/// <summary>One run of a laid-out line: its text, style and position relative to the line's left edge.</summary>
public sealed record QuickLookRun(string Text, QuickLookTextStyle Style, double XOffset, double Width);

/// <summary>One drawable primitive of a quick-look page. Coordinates are points, origin the page's TOP-LEFT (ADR 1269 §3).</summary>
public abstract record QuickLookElement;

/// <summary>
/// One laid-out line of text. <see cref="Y"/> is the top of the line's box; the host draws each run at
/// <c>X + run.XOffset</c> with its own font engine, sizing glyphs from the run's style.
/// </summary>
public sealed record QuickLookTextLine(double X, double Y, double Width, double Height, IReadOnlyList<QuickLookRun> Runs) : QuickLookElement;

/// <summary>A filled and/or stroked rectangle (cell backgrounds, borders, table grid, slide shapes).</summary>
public sealed record QuickLookRectangle(double X, double Y, double Width, double Height, string? Fill = null, string? Stroke = null, double StrokeWidth = 0) : QuickLookElement;

/// <summary>A straight line (table rule, slide shape outline).</summary>
public sealed record QuickLookLine(double X1, double Y1, double X2, double Y2, string Stroke, double StrokeWidth) : QuickLookElement;

/// <summary>A placed image: a cell, paragraph or slide picture; bytes are the embedded media as stored.</summary>
public sealed record QuickLookImage(double X, double Y, double Width, double Height, byte[] Bytes, string ContentType) : QuickLookElement;

/// <summary>One rendered page of a quick-look document, points, TOP-LEFT origin.</summary>
public sealed record QuickLookPage(double Width, double Height, IReadOnlyList<QuickLookElement> Elements);

/// <summary>A word with its box, normalised 0..1 with a TOP-LEFT origin — the same shape as a PDF's text layout.</summary>
public sealed record QuickLookWord(string Text, double X, double Y, double Width, double Height);

/// <summary>
/// A quick look at an office/OpenDocument document: the pages of positioned primitives a host draws. Text is kept
/// (the runs of every line), so find-in-document works over the quick look's own words.
/// </summary>
public sealed class QuickLookDocument
{
    public QuickLookDocument(IReadOnlyList<QuickLookPage> pages, bool truncated = false, string? title = null)
    {
        Pages = pages;
        Truncated = truncated;
        Title = title;
    }

    public IReadOnlyList<QuickLookPage> Pages { get; }

    /// <summary>True when a format or page cap stopped the layout: what is shown is the beginning of the document.</summary>
    public bool Truncated { get; }

    public string? Title { get; }

    /// <summary>
    /// Every word of every page, normalised 0..1 with a top-left origin within its page — per page, in page order.
    /// What find-in-document searches over a quick-look preview (ADR 1269 §3).
    /// </summary>
    public IReadOnlyList<IReadOnlyList<QuickLookWord>> Words(ITextMeasurer? measurer = null)
    {
        var measure = measurer ?? EstimatedTextMeasurer.Instance;
        var pages = new List<IReadOnlyList<QuickLookWord>>(Pages.Count);
        foreach (var page in Pages)
        {
            var words = new List<QuickLookWord>();
            if (page.Width > 0 && page.Height > 0)
            {
                foreach (var line in page.Elements.OfType<QuickLookTextLine>())
                {
                    foreach (var run in line.Runs)
                    {
                        AddWords(words, page, line, run, measure);
                    }
                }
            }

            pages.Add(words);
        }

        return pages;
    }

    private static void AddWords(List<QuickLookWord> words, QuickLookPage page, QuickLookTextLine line, QuickLookRun run, ITextMeasurer measure)
    {
        var index = 0;
        while (index < run.Text.Length)
        {
            while (index < run.Text.Length && char.IsWhiteSpace(run.Text[index]))
            {
                index++;
            }

            var start = index;
            while (index < run.Text.Length && !char.IsWhiteSpace(run.Text[index]))
            {
                index++;
            }

            if (index == start)
            {
                break;
            }

            var text = run.Text[start..index];
            var prefix = measure.Measure(run.Text[..start], run.Style);
            var width = measure.Measure(text, run.Style);
            words.Add(new QuickLookWord(
                text,
                (line.X + run.XOffset + prefix) / page.Width,
                line.Y / page.Height,
                width / page.Width,
                line.Height / page.Height));
        }
    }
}

/// <summary>Measures styled text in points, so the leaf can wrap and paginate without a UI framework.</summary>
public interface ITextMeasurer
{
    double Measure(string text, QuickLookTextStyle style);
}

/// <summary>
/// The dependency-free measurer both clients can share so their quick-look pagination agrees: per-character
/// advance estimates by class × the font size (bold slightly wider). The hosts may pass their own
/// <see cref="ITextMeasurer"/> with real font metrics; the pagination arithmetic stays in the leaf either way.
/// </summary>
public sealed class EstimatedTextMeasurer : ITextMeasurer
{
    public static EstimatedTextMeasurer Instance { get; } = new();

    public double Measure(string text, QuickLookTextStyle style)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        double units = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            units += WidthOf(rune);
        }

        return units * Math.Max(1, style.FontSize) * (style.Bold ? 1.05 : 1.0);
    }

    private static double WidthOf(Rune rune) => rune.Value switch
    {
        ' ' => 0.28,
        '\t' => 1.12,
        >= '0' and <= '9' => 0.56,
        >= 'A' and <= 'Z' => 0.66,
        >= 'a' and <= 'z' => 0.52,
        < 128 => 0.5,
        >= 0x2E80 => 1.0,
        _ => 0.6,
    };
}
