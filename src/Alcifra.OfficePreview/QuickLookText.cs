using System.Text;

namespace Alcifra.OfficePreview;

internal sealed record TextLayoutResult(IReadOnlyList<QuickLookTextLine> Lines, double Height);

/// <summary>
/// Wraps styled runs into lines that fit a width (ADR 1269 §3: the pagination arithmetic lives in the leaf, so
/// desktop and phone agree). A line is emitted as <see cref="QuickLookTextLine"/> with each run's offset and width
/// measured by the <see cref="ITextMeasurer"/>; an empty paragraph occupies one line's height and no line.
/// </summary>
internal static class QuickLookText
{
    private readonly record struct Piece(string Text, QuickLookTextStyle Style, double Width);

    public static double LineHeight(QuickLookTextStyle style) => Math.Max(1, style.FontSize) * 1.28;

    public static QuickLookTextStyle Normalized(QuickLookTextStyle style) =>
        style.FontSize > 0 ? style : style with { FontSize = 11 };

    public static TextLayoutResult Layout(
        IReadOnlyList<(string Text, QuickLookTextStyle Style)> runs,
        double x, double maxWidth, double y, QuickLookAlignment alignment, ITextMeasurer measurer, double defaultFontSize = 11)
    {
        var lines = new List<QuickLookTextLine>();
        var defaultHeight = LineHeight(new QuickLookTextStyle(null, defaultFontSize > 0 ? defaultFontSize : 11));
        if (runs.Count == 0 || runs.All(r => string.IsNullOrEmpty(r.Text)))
        {
            return new TextLayoutResult(lines, defaultHeight);
        }

        if (maxWidth <= 0)
        {
            return new TextLayoutResult(lines, defaultHeight);
        }

        var current = new List<Piece>();
        var currentWidth = 0.0;
        var cursorY = y;
        var lineHeight = 0.0;
        var lineHasGlyph = false;

        void EmitLine()
        {
            var lineX = alignment switch
            {
                QuickLookAlignment.Center => x + Math.Max(0, (maxWidth - currentWidth) / 2),
                QuickLookAlignment.Right => x + Math.Max(0, maxWidth - currentWidth),
                _ => x,
            };

            // Merge adjacent pieces of the same style, so a word split only for measuring stays one run.
            var lineRuns = new List<QuickLookRun>();
            double offset = 0;
            foreach (var piece in current)
            {
                if (lineRuns.Count > 0 && Equals(lineRuns[^1].Style, piece.Style))
                {
                    var previous = lineRuns[^1];
                    lineRuns[^1] = previous with { Text = previous.Text + piece.Text, Width = previous.Width + piece.Width };
                }
                else
                {
                    lineRuns.Add(new QuickLookRun(piece.Text, piece.Style, offset, piece.Width));
                }

                offset += piece.Width;
            }

            lines.Add(new QuickLookTextLine(lineX, cursorY, currentWidth, lineHeight, lineRuns));
        }

        void Flush()
        {
            if (lineHasGlyph && current.Count > 0)
            {
                EmitLine();
            }

            cursorY += lineHeight > 0 ? lineHeight : defaultHeight;
            current.Clear();
            currentWidth = 0;
            lineHeight = 0;
            lineHasGlyph = false;
        }

        void PlaceToken(string token, QuickLookTextStyle style, double width, double height)
        {
            current.Add(new Piece(token, style, width));
            currentWidth += width;
            lineHasGlyph = true;
            if (lineHeight < height)
            {
                lineHeight = height;
            }
        }

        void PlaceWord(string word, QuickLookTextStyle style, double height)
        {
            var wordWidth = measurer.Measure(word, style);
            if (currentWidth + wordWidth > maxWidth && lineHasGlyph)
            {
                while (current.Count > 0 && string.IsNullOrWhiteSpace(current[^1].Text))
                {
                    currentWidth -= current[^1].Width;
                    current.RemoveAt(current.Count - 1);
                }

                if (lineHeight < height)
                {
                    lineHeight = height;
                }

                Flush();
            }

            if (currentWidth + wordWidth <= maxWidth || !lineHasGlyph && wordWidth <= maxWidth)
            {
                PlaceToken(word, style, wordWidth, height);
                return;
            }

            // A single word wider than the line: break it by rune.
            var chunk = new StringBuilder();
            var chunkWidth = 0.0;
            foreach (var rune in word.EnumerateRunes())
            {
                var text = rune.ToString();
                var width = measurer.Measure(text, style);
                if (currentWidth + chunkWidth + width > maxWidth && (lineHasGlyph || chunk.Length > 0))
                {
                    if (chunk.Length > 0)
                    {
                        PlaceToken(chunk.ToString(), style, chunkWidth, height);
                        chunk.Clear();
                        chunkWidth = 0;
                    }

                    Flush();
                }

                chunk.Append(text);
                chunkWidth += width;
            }

            if (chunk.Length > 0)
            {
                PlaceToken(chunk.ToString(), style, chunkWidth, height);
            }
        }

        void AddSegment(string segment, QuickLookTextStyle style, double height)
        {
            var index = 0;
            while (index < segment.Length)
            {
                var isSpace = char.IsWhiteSpace(segment[index]);
                var end = index;
                while (end < segment.Length && char.IsWhiteSpace(segment[end]) == isSpace)
                {
                    end++;
                }

                var token = segment[index..end];
                index = end;
                if (isSpace)
                {
                    if (!lineHasGlyph)
                    {
                        continue;
                    }

                    var width = measurer.Measure(token, style);
                    if (currentWidth + width <= maxWidth)
                    {
                        current.Add(new Piece(token, style, width));
                        currentWidth += width;
                        if (lineHeight < height)
                        {
                            lineHeight = height;
                        }
                    }

                    continue;
                }

                PlaceWord(token, style, height);
            }
        }

        foreach (var (text, rawStyle) in runs)
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var style = Normalized(rawStyle);
            var height = LineHeight(style);
            var start = 0;
            for (var i = 0; i <= text.Length; i++)
            {
                if (i == text.Length || text[i] is '\n' or '\r' or '\v')
                {
                    if (i > start)
                    {
                        AddSegment(text[start..i], style, height);
                    }

                    if (i < text.Length)
                    {
                        if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        {
                            i++;
                        }

                        if (lineHeight < height)
                        {
                            lineHeight = height;
                        }

                        Flush();
                    }

                    start = i + 1;
                }
            }
        }

        if (current.Count > 0 || lineHeight > 0)
        {
            Flush();
        }

        return new TextLayoutResult(lines, cursorY - y);
    }
}
