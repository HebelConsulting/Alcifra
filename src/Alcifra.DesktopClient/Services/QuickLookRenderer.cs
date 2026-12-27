using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Alcifra.OfficePreview;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Draws the shared quick-look page model (ADR 1269 §3) to Avalonia bitmaps with Skia, at the same 2× scale as the
/// PDFium pages, so the preview pane shows quick-look pages like any other: rectangles, lines, embedded images and
/// each text line's runs (colour, bold/italic, highlight, underline/strike drawn as rules).
/// </summary>
public static class QuickLookRenderer
{
    private const double RenderScale = 2;
    private static readonly IBrush PageBackground = Brushes.White;

    public static List<Bitmap> RenderPages(QuickLookDocument document)
    {
        var pages = new List<Bitmap>(document.Pages.Count);
        foreach (var page in document.Pages)
        {
            pages.Add(RenderPage(page));
        }

        return pages;
    }

    public static Bitmap RenderPage(QuickLookPage page)
    {
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(page.Width * RenderScale));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(page.Height * RenderScale));
        using var target = new RenderTargetBitmap(new PixelSize(pixelWidth, pixelHeight), new Vector(96 * RenderScale, 96 * RenderScale));
        using (var context = target.CreateDrawingContext())
        {
            context.DrawRectangle(PageBackground, null, new Rect(0, 0, page.Width, page.Height));
            foreach (var element in page.Elements)
            {
                switch (element)
                {
                    case QuickLookRectangle rectangle:
                        DrawRectangle(context, rectangle);
                        break;
                    case QuickLookLine line:
                        DrawLine(context, line);
                        break;
                    case QuickLookImage image:
                        DrawImage(context, image);
                        break;
                    case QuickLookTextLine text:
                        DrawTextLine(context, text);
                        break;
                }
            }
        }

        using var buffer = new MemoryStream();
        target.Save(buffer);
        buffer.Position = 0;
        return new Bitmap(buffer);
    }

    private static void DrawRectangle(DrawingContext context, QuickLookRectangle rectangle)
    {
        if (rectangle.Width <= 0 || rectangle.Height <= 0)
        {
            return;
        }

        var fill = BrushOf(rectangle.Fill);
        var pen = rectangle.Stroke is not null && rectangle.StrokeWidth > 0
            ? new Pen(BrushOf(rectangle.Stroke) ?? Brushes.Gray, rectangle.StrokeWidth)
            : null;
        context.DrawRectangle(fill, pen, new Rect(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height));
    }

    private static void DrawLine(DrawingContext context, QuickLookLine line)
    {
        var pen = new Pen(BrushOf(line.Stroke) ?? Brushes.Gray, Math.Max(0.3, line.StrokeWidth));
        context.DrawLine(pen, new Point(line.X1, line.Y1), new Point(line.X2, line.Y2));
    }

    private static void DrawImage(DrawingContext context, QuickLookImage image)
    {
        if (image.Width <= 0 || image.Height <= 0)
        {
            return;
        }

        try
        {
            using var stream = new MemoryStream(image.Bytes);
            using var bitmap = new Bitmap(stream);
            var size = bitmap.Size;
            context.DrawImage(bitmap, new Rect(0, 0, size.Width, size.Height), new Rect(image.X, image.Y, image.Width, image.Height));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // An image this build cannot decode keeps its box, so the layout stays honest.
            context.DrawRectangle(new SolidColorBrush(Color.Parse("#F5F5F5")), new Pen(Brushes.Gray, 0.75), new Rect(image.X, image.Y, image.Width, image.Height));
        }
    }

    private static void DrawTextLine(DrawingContext context, QuickLookTextLine line)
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
                context.DrawRectangle(highlight, null, new Rect(x, line.Y, Math.Max(1, run.Width), line.Height));
            }

            var family = string.IsNullOrWhiteSpace(style.FontFamily) ? FontFamily.Default : new FontFamily(style.FontFamily);
            var typeface = new Typeface(family, style.Italic ? FontStyle.Italic : FontStyle.Normal, style.Bold ? FontWeight.Bold : FontWeight.Normal);
            var brush = BrushOf(style.Color) ?? Brushes.Black;
            var formatted = new FormattedText(run.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, Math.Max(1, style.FontSize), brush);
            context.DrawText(formatted, new Point(x, line.Y));

            if (style.Underline || style.Strikethrough)
            {
                var pen = new Pen(brush, Math.Max(0.5, style.FontSize / 14));
                if (style.Underline)
                {
                    context.DrawLine(pen, new Point(x, line.Y + line.Height * 0.82), new Point(x + run.Width, line.Y + line.Height * 0.82));
                }

                if (style.Strikethrough)
                {
                    context.DrawLine(pen, new Point(x, line.Y + line.Height * 0.55), new Point(x + run.Width, line.Y + line.Height * 0.55));
                }
            }
        }
    }

    private static IBrush? BrushOf(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        try
        {
            return new SolidColorBrush(Color.Parse(hex));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
