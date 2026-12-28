using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Alcifra.PdfAnnotations;

/// <summary>
/// Text drawn with the embedded faces: Noto Sans primary, Noto Sans Symbols 2 for the characters it lacks (#2451).
/// Shared by the flattened mark writer and the quick-look PDF writer, so the symbol fallback is one implementation.
/// </summary>
internal static class PdfText
{
    public static void Draw(XGraphics gfx, string text, double size, XBrush brush, XRect box, XStringFormat format,
        XFontStyleEx style = XFontStyleEx.Regular)
    {
        if (string.IsNullOrEmpty(text) || text.All(EmbeddedFont.Covers))
        {
            gfx.DrawString(text, Font(size, symbols: false, style), brush, box, format);
            return;
        }

        // Split into runs of consecutive characters the SAME face covers, so each run keeps its own kerning and the
        // alignment matches what DrawString would have produced. A character NEITHER face has stays with the primary.
        var runs = new List<(string Text, bool Symbols)>();
        foreach (var c in text)
        {
            var symbols = !EmbeddedFont.Covers(c) && EmbeddedFont.SymbolsCover(c);
            if (runs.Count > 0 && runs[^1].Symbols == symbols)
            {
                runs[^1] = (runs[^1].Text + c, symbols);
            }
            else
            {
                runs.Add((c.ToString(), symbols));
            }
        }

        var fonts = runs.Select(run => Font(size, run.Symbols, style)).ToList();
        var widths = runs.Select((run, i) => gfx.MeasureString(run.Text, fonts[i]).Width).ToList();
        var height = gfx.MeasureString("Ag", Font(size, symbols: false, style)).Height;
        var x = format.Alignment == XStringAlignment.Center ? box.X + ((box.Width - widths.Sum()) / 2) : box.X;
        var y = format.LineAlignment == XLineAlignment.Center ? box.Y + ((box.Height - height) / 2) : box.Y;
        for (var i = 0; i < runs.Count; i++)
        {
            gfx.DrawString(runs[i].Text, fonts[i], brush, new XRect(x, y, box.Width, box.Height), XStringFormats.TopLeft);
            x += widths[i];
        }
    }

    private static XFont Font(double size, bool symbols, XFontStyleEx style) =>
        new(symbols ? EmbeddedFont.SymbolsFamily : EmbeddedFont.Family, size, style,
            new XPdfFontOptions(PdfFontEncoding.Unicode));
}
