using System.Globalization;
using Alcifra.OfficePreview;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Alcifra.PdfAnnotations;

/// <summary>
/// Draws a quick-look page model to PDF (ADR 1275): the server's preview when no Gotenberg is configured. Pages are
/// the model's point sizes (top-left origin), text is drawn with the embedded Noto faces (color, highlight and
/// underline/strike; the symbols face per run), and pictures fall back to a placeholder box where PDFsharp cannot
/// decode them. No annotations are added — the quick-look model has none (ADR 1268).
/// </summary>
public static class QuickLookPdf
{
    /// <summary>Renders the quick-look pages to PDF bytes.</summary>
    /// <exception cref="PdfEmbeddingException">The PDF could not be written.</exception>
    public static byte[] Write(QuickLookDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        EmbeddedFont.Register();
        try
        {
            using var pdf = new PdfDocument();
            if (document.Title is { Length: > 0 } title)
            {
                pdf.Info.Title = title;
            }

            if (document.Pages.Count == 0)
            {
                DrawPage(pdf, new QuickLookPage(595, 842, []));
            }
            else
            {
                foreach (var page in document.Pages)
                {
                    DrawPage(pdf, page);
                }
            }

            using var output = new MemoryStream();
            pdf.Save(output, false);
            return output.ToArray();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new PdfEmbeddingException("The quick-look PDF could not be written.", e);
        }
    }

    private static void DrawPage(PdfDocument pdf, QuickLookPage page)
    {
        var width = Math.Max(1, page.Width);
        var height = Math.Max(1, page.Height);
        var pdfPage = pdf.AddPage();
        pdfPage.Width = XUnit.FromPoint(width);
        pdfPage.Height = XUnit.FromPoint(height);
        using var gfx = XGraphics.FromPdfPage(pdfPage);
        gfx.DrawRectangle(XBrushes.White, 0, 0, width, height);

        foreach (var element in page.Elements)
        {
            switch (element)
            {
                case QuickLookRectangle rectangle:
                    DrawRectangle(gfx, rectangle);
                    break;
                case QuickLookLine line:
                    DrawLine(gfx, line);
                    break;
                case QuickLookImage image:
                    DrawImage(gfx, image);
                    break;
                case QuickLookTextLine text:
                    DrawTextLine(gfx, text);
                    break;
            }
        }
    }

    private static void DrawRectangle(XGraphics gfx, QuickLookRectangle rectangle)
    {
        if (rectangle.Width <= 0 || rectangle.Height <= 0)
        {
            return;
        }

        var fill = BrushOf(rectangle.Fill);
        var pen = rectangle.Stroke is not null && rectangle.StrokeWidth > 0
            ? new XPen(ColourOf(rectangle.Stroke, XColors.Gray), rectangle.StrokeWidth)
            : null;
        if (fill is not null && pen is not null)
        {
            gfx.DrawRectangle(pen, fill, rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height);
        }
        else if (fill is not null)
        {
            gfx.DrawRectangle(fill, rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height);
        }
        else if (pen is not null)
        {
            gfx.DrawRectangle(pen, rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height);
        }
    }

    private static void DrawLine(XGraphics gfx, QuickLookLine line)
    {
        var pen = new XPen(ColourOf(line.Stroke, XColors.Gray), Math.Max(0.3, line.StrokeWidth));
        gfx.DrawLine(pen, line.X1, line.Y1, line.X2, line.Y2);
    }

    private static void DrawImage(XGraphics gfx, QuickLookImage image)
    {
        if (image.Width <= 0 || image.Height <= 0)
        {
            return;
        }

        try
        {
            using var stream = new MemoryStream(image.Bytes);
            using var picture = XImage.FromStream(stream);
            gfx.DrawImage(picture, image.X, image.Y, image.Width, image.Height);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A picture PDFsharp cannot decode keeps its box, exactly as the desktop renderer does.
            DrawPlaceholder(gfx, image.X, image.Y, image.Width, image.Height);
        }
    }

    private static void DrawTextLine(XGraphics gfx, QuickLookTextLine line)
    {
        foreach (var run in line.Runs)
        {
            if (run.Text.Length == 0)
            {
                continue;
            }

            var style = run.Style;
            var x = line.X + run.XOffset;
            if (style.Highlight is not null && BrushOf(style.Highlight) is { } highlight)
            {
                gfx.DrawRectangle(highlight, x, line.Y, Math.Max(1, run.Width), line.Height);
            }

            var colour = ColourOf(style.Color, XColors.Black);
            var brush = new XSolidBrush(colour);
            var fontSize = Math.Max(1, style.FontSize);
            var fontStyle = style.Bold && style.Italic ? XFontStyleEx.BoldItalic
                : style.Bold ? XFontStyleEx.Bold
                : style.Italic ? XFontStyleEx.Italic
                : XFontStyleEx.Regular;
            PdfText.Draw(gfx, run.Text, fontSize, brush,
                new XRect(x, line.Y, Math.Max(1, run.Width), Math.Max(1, line.Height)), XStringFormats.TopLeft, fontStyle);

            if (style.Underline || style.Strikethrough)
            {
                var pen = new XPen(colour, Math.Max(0.5, fontSize / 14));
                if (style.Underline)
                {
                    gfx.DrawLine(pen, x, line.Y + line.Height * 0.82, x + run.Width, line.Y + line.Height * 0.82);
                }

                if (style.Strikethrough)
                {
                    gfx.DrawLine(pen, x, line.Y + line.Height * 0.55, x + run.Width, line.Y + line.Height * 0.55);
                }
            }
        }
    }

    private static void DrawPlaceholder(XGraphics gfx, double x, double y, double width, double height)
    {
        var fill = new XSolidBrush(ColourOf("#F5F5F5", XColors.LightGray));
        var pen = new XPen(XColors.Gray, 0.75);
        gfx.DrawRectangle(pen, fill, x, y, width, height);
    }

    private static XSolidBrush? BrushOf(string? hex) =>
        hex is not null && TryParseColour(hex, out var colour) ? new XSolidBrush(colour) : null;

    private static XColor ColourOf(string? hex, XColor fallback) =>
        hex is not null && TryParseColour(hex, out var colour) ? colour : fallback;

    private static bool TryParseColour(string hex, out XColor colour)
    {
        colour = XColors.Black;
        var value = hex.Trim();
        if (value.StartsWith('#'))
        {
            value = value[1..];
        }

        if (value.Length == 3)
        {
            value = string.Concat(value.Select(c => $"{c}{c}"));
        }

        if (value.Length != 6
            || !int.TryParse(value.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            || !int.TryParse(value.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            || !int.TryParse(value.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return false;
        }

        colour = XColor.FromArgb(r, g, b);
        return true;
    }
}
