using System.Globalization;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

/// <summary>
/// Reads .odp (OpenDocument presentation) into quick-look slide pages: frames (text boxes and pictures), rectangles
/// and custom shapes with solid fill/outline, lines, text runs with span formatting and list bullets, and tables
/// inside frames. Animations, charts and SmartArt are out of the contract (ADR 1269 §3).
/// </summary>
internal static class OdpQuickLook
{
    public static QuickLookDocument? Parse(byte[] bytes, ITextMeasurer measurer, QuickLookOptions options)
    {
        using var package = QuickLookPackage.Open(bytes, options);
        if (package is null)
        {
            return null;
        }

        var content = package.ReadXml("content.xml");
        var presentation = content?.Root?.All("presentation").FirstOrDefault();
        if (presentation is null)
        {
            return null;
        }

        var styles = OdfStyleSet.Load(package);
        var (width, height) = ReadPageSize(package);
        var pages = new List<QuickLookPage>();
        var truncated = false;
        foreach (var page in presentation.Children("page"))
        {
            if (pages.Count >= options.MaxPages)
            {
                truncated = true;
                break;
            }

            var elements = new List<QuickLookElement>();
            ReadElements(page, elements, styles, package, measurer, width, height);
            pages.Add(new QuickLookPage(width, height, elements));
        }

        return pages.Count == 0 ? null : new QuickLookDocument(pages, truncated);
    }

    private static (double Width, double Height) ReadPageSize(QuickLookPackage package)
    {
        var properties = package.ReadXml("styles.xml")?.Root?.All("page-layout-properties").FirstOrDefault()
            ?? package.ReadXml("content.xml")?.Root?.All("page-layout-properties").FirstOrDefault();
        var width = OdfStyleSet.Length(properties?.AttributeValue("page-width")) ?? 793.7;
        var height = OdfStyleSet.Length(properties?.AttributeValue("page-height")) ?? 595.3;
        return (width > 50 ? width : 793.7, height > 50 ? height : 595.3);
    }

    private static void ReadElements(XElement container, List<QuickLookElement> elements, OdfStyleSet styles, QuickLookPackage package,
        ITextMeasurer measurer, double pageWidth, double pageHeight)
    {
        foreach (var element in container.Elements())
        {
            switch (element.Name.LocalName)
            {
                case "frame":
                    ReadFrame(element, elements, styles, package, measurer);
                    break;
                case "rect" or "custom-shape" or "ellipse" or "circle":
                    ReadShape(element, elements, styles, measurer);
                    break;
                case "line" or "connector":
                    ReadLine(element, elements, styles);
                    break;
                case "g":
                    ReadElements(element, elements, styles, package, measurer, pageWidth, pageHeight);
                    break;
                case "table":
                    ReadTable(element, 0, 0, pageWidth, elements, styles, measurer);
                    break;
            }
        }
    }

    private static (double X, double Y, double W, double H)? Box(XElement element)
    {
        var x = OdfStyleSet.Length(element.AttributeValue("x"));
        var y = OdfStyleSet.Length(element.AttributeValue("y"));
        var w = OdfStyleSet.Length(element.AttributeValue("width"));
        var h = OdfStyleSet.Length(element.AttributeValue("height"));
        if (x is null || y is null || w is null || h is null || w <= 0 || h <= 0)
        {
            return null;
        }

        return (x.Value, y.Value, w.Value, h.Value);
    }

    private static void ReadFrame(XElement frame, List<QuickLookElement> elements, OdfStyleSet styles, QuickLookPackage package, ITextMeasurer measurer)
    {
        var box = Box(frame);
        if (box is null)
        {
            return;
        }

        var (x, y, w, h) = box.Value;
        var resolved = styles.Resolve(frame.AttributeValue("style-name"));
        if (resolved.Fill is not null || resolved.Stroke is not null)
        {
            elements.Add(new QuickLookRectangle(x, y, w, h, resolved.Fill, resolved.Stroke, resolved.StrokeWidth ?? 0));
        }

        foreach (var child in frame.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "image":
                    var href = child.AttributeValue("href");
                    var image = href is null ? null : package.ReadImage(QuickLookPackage.Normalize(href.TrimStart('/')));
                    if (image is not null)
                    {
                        elements.Add(new QuickLookImage(x, y, w, h, image.Bytes, image.ContentType));
                    }
                    else
                    {
                        elements.Add(new QuickLookRectangle(x, y, w, h, Fill: "#F5F5F5", Stroke: "#BBBBBB", StrokeWidth: 0.75));
                    }

                    break;
                case "text-box":
                    ReadTextBox(child, x, y, w, elements, styles, measurer);
                    break;
                case "table":
                    ReadTable(child, x, y, w, elements, styles, measurer);
                    break;
            }
        }
    }

    private static void ReadShape(XElement shape, List<QuickLookElement> elements, OdfStyleSet styles, ITextMeasurer measurer)
    {
        var box = Box(shape);
        if (box is null)
        {
            return;
        }

        var (x, y, w, h) = box.Value;
        var resolved = styles.Resolve(shape.AttributeValue("style-name"));
        if (resolved.Fill is not null || resolved.Stroke is not null)
        {
            elements.Add(new QuickLookRectangle(x, y, w, h, resolved.Fill, resolved.Stroke, resolved.StrokeWidth ?? 0));
        }

        ReadTextBox(shape, x, y, w, elements, styles, measurer);
    }

    private static void ReadLine(XElement line, List<QuickLookElement> elements, OdfStyleSet styles)
    {
        var x1 = OdfStyleSet.Length(line.AttributeValue("x1")) ?? 0;
        var y1 = OdfStyleSet.Length(line.AttributeValue("y1")) ?? 0;
        var x2 = OdfStyleSet.Length(line.AttributeValue("x2")) ?? 0;
        var y2 = OdfStyleSet.Length(line.AttributeValue("y2")) ?? 0;
        var resolved = styles.Resolve(line.AttributeValue("style-name"));
        elements.Add(new QuickLookLine(x1, y1, x2, y2, resolved.Stroke ?? "#111111", resolved.StrokeWidth ?? 1));
    }

    private static double ReadTextBox(XElement container, double x, double y, double width, List<QuickLookElement> elements, OdfStyleSet styles, ITextMeasurer measurer)
    {
        const double inset = 4;
        var cursor = y + inset;
        var textWidth = Math.Max(10, width - 2 * inset);
        cursor = ReadBlocks(container, x + inset, cursor, textWidth, elements, styles, measurer, string.Empty);
        return cursor - y;
    }

    private static double ReadBlocks(XElement container, double x, double y, double width, List<QuickLookElement> elements, OdfStyleSet styles,
        ITextMeasurer measurer, string marker)
    {
        var cursor = y;
        foreach (var child in container.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "p" or "h":
                    var resolved = styles.Resolve(child.AttributeValue("style-name"));
                    var defaultSize = child.Name.LocalName == "h" ? 28 : 18;
                    var style = new QuickLookTextStyle(null, resolved.FontSize ?? defaultSize, resolved.Bold, resolved.Italic, resolved.Underline,
                        resolved.Strike, resolved.Color ?? "#111111", resolved.TextBackground);
                    var runs = ReadRuns(child, style, styles);
                    if (marker.Length > 0 && runs.Count > 0)
                    {
                        runs.Insert(0, (marker, style));
                    }

                    if (runs.Count == 0)
                    {
                        cursor += style.FontSize * 1.28;
                        continue;
                    }

                    var layout = QuickLookText.Layout(runs, x, width, cursor, resolved.Alignment ?? QuickLookAlignment.Left, measurer, style.FontSize);
                    elements.AddRange(layout.Lines);
                    cursor += layout.Height;
                    break;
                case "list":
                    foreach (var item in child.Children("list-item"))
                    {
                        cursor = ReadListItem(item, x, cursor, width, elements, styles, measurer);
                    }

                    break;
                case "list-item" or "list-header":
                    cursor = ReadBlocks(child, x, cursor, width, elements, styles, measurer, marker);
                    break;
            }
        }

        return cursor;
    }

    // Renders one list item's paragraphs with a bullet, descending into nested lists indented.
    private static double ReadListItem(XElement item, double x, double y, double width, List<QuickLookElement> elements, OdfStyleSet styles, ITextMeasurer measurer)
    {
        var cursor = y;
        foreach (var child in item.Elements())
        {
            if (child.Name.LocalName is "p" or "h")
            {
                var resolved = styles.Resolve(child.AttributeValue("style-name"));
                var style = new QuickLookTextStyle(null, resolved.FontSize ?? 18, resolved.Bold, resolved.Italic, resolved.Underline,
                    resolved.Strike, resolved.Color ?? "#111111", resolved.TextBackground);
                var runs = ReadRuns(child, style, styles);
                runs.Insert(0, ("• ", style));
                var layout = QuickLookText.Layout(runs, x, width, cursor, resolved.Alignment ?? QuickLookAlignment.Left, measurer, style.FontSize);
                elements.AddRange(layout.Lines);
                cursor += layout.Height;
            }
            else if (child.Name.LocalName == "list")
            {
                foreach (var nested in child.Children("list-item"))
                {
                    cursor = ReadListItem(nested, x + 12, cursor, Math.Max(10, width - 12), elements, styles, measurer);
                }
            }
        }

        return cursor;
    }

    private static List<(string Text, QuickLookTextStyle Style)> ReadRuns(XElement paragraph, QuickLookTextStyle baseStyle, OdfStyleSet styles)
    {
        var runs = new List<(string Text, QuickLookTextStyle Style)>();
        var buffer = new System.Text.StringBuilder();
        var current = baseStyle;
        void Flush()
        {
            if (buffer.Length == 0)
            {
                return;
            }

            var text = buffer.ToString();
            buffer.Clear();
            if (runs.Count > 0 && Equals(runs[^1].Style, current))
            {
                runs[^1] = (runs[^1].Text + text, current);
            }
            else
            {
                runs.Add((text, current));
            }
        }

        void Walk(XElement container, QuickLookTextStyle style)
        {
            var previous = current;
            current = style;
            foreach (var node in container.Nodes())
            {
                if (node is XText text)
                {
                    buffer.Append(Collapse(text.Value));
                }
                else if (node is XElement element)
                {
                    switch (element.Name.LocalName)
                    {
                        case "span":
                            Flush();
                            var span = styles.Resolve(element.AttributeValue("style-name"));
                            var spanStyle = style with
                            {
                                Bold = style.Bold || span.Bold,
                                Italic = style.Italic || span.Italic,
                                Underline = style.Underline || span.Underline,
                                Strikethrough = style.Strikethrough || span.Strike,
                                FontSize = span.FontSize ?? style.FontSize,
                                Color = span.Color ?? style.Color,
                                Highlight = span.TextBackground ?? style.Highlight,
                            };
                            Walk(element, spanStyle);
                            break;
                        case "s":
                            buffer.Append(' ', int.TryParse(element.AttributeValue("c"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? Math.Clamp(count, 1, 64) : 1);
                            break;
                        case "tab":
                            buffer.Append("    ");
                            break;
                        case "line-break":
                            buffer.Append('\n');
                            break;
                    }
                }
            }

            // Flush while the span's style is still current; restoring first would tag its text with the outer style.
            Flush();
            current = previous;
        }

        Walk(paragraph, baseStyle);
        Flush();
        return runs;
    }

    private static string Collapse(string value)
    {
        var result = new System.Text.StringBuilder(value.Length);
        var lastSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace)
                {
                    result.Append(' ');
                }

                lastSpace = true;
            }
            else
            {
                result.Append(ch);
                lastSpace = false;
            }
        }

        return result.ToString();
    }

    private static void ReadTable(XElement table, double originX, double originY, double maxWidth, List<QuickLookElement> elements, OdfStyleSet styles, ITextMeasurer measurer)
    {
        var columns = new List<double>();
        foreach (var column in table.Elements().Where(e => e.Name.LocalName == "table-column"))
        {
            var repeat = Math.Clamp(ParseInt(column.AttributeValue("number-columns-repeated"), 1), 1, 50);
            var width = styles.Resolve(column.AttributeValue("style-name")).ColumnWidth ?? 60;
            for (var i = 0; i < repeat && columns.Count < 50; i++)
            {
                columns.Add(width > 0 ? width : 60);
            }
        }

        var rows = table.Children("table-row").ToList();
        if (rows.Count == 0)
        {
            return;
        }

        if (columns.Count == 0)
        {
            columns = Enumerable.Repeat(Math.Min(80, maxWidth / 4), 4).ToList();
        }

        var total = columns.Sum();
        if (total > maxWidth)
        {
            var scale = maxWidth / total;
            columns = columns.Select(w => w * scale).ToList();
        }

        var y = originY;
        const double padding = 3;
        foreach (var row in rows)
        {
            var cells = new List<(double X, double Width, List<QuickLookTextLine> Lines, string? Fill)>();
            var column = 0;
            var height = 16.0;
            foreach (var cell in row.Elements())
            {
                if (cell.Name.LocalName == "covered-table-cell")
                {
                    column += Math.Clamp(ParseInt(cell.AttributeValue("number-columns-repeated"), 1), 1, 50);
                    continue;
                }

                if (cell.Name.LocalName != "table-cell")
                {
                    continue;
                }

                var span = Math.Clamp(ParseInt(cell.AttributeValue("number-columns-spanned"), 1), 1, 50);
                var repeat = Math.Clamp(ParseInt(cell.AttributeValue("number-columns-repeated"), 1), 1, 50);
                var width = columns.Skip(Math.Min(column, columns.Count - 1)).Take(span).Sum();
                var resolved = styles.Resolve(cell.AttributeValue("style-name"));
                var lines = new List<QuickLookTextLine>();
                foreach (var paragraph in cell.Children("p"))
                {
                    var style = new QuickLookTextStyle(null, resolved.FontSize ?? 12, resolved.Bold, resolved.Italic, resolved.Underline,
                        resolved.Strike, resolved.Color ?? "#111111", resolved.TextBackground);
                    var runs = ReadRuns(paragraph, style, styles);
                    var layout = QuickLookText.Layout(runs, padding + 2, Math.Max(8, width - 2 * padding - 2), padding, QuickLookAlignment.Left, measurer, style.FontSize);
                    lines.AddRange(layout.Lines);
                    height = Math.Max(height, layout.Height + 2 * padding);
                }

                var copies = Math.Min(repeat, Math.Max(1, columns.Count - column));
                for (var i = 0; i < copies && column < columns.Count; i++, column++)
                {
                    cells.Add((originX + columns.Take(column).Sum(), columns[column], lines, resolved.Fill));
                }

                column += span - 1;
            }

            var x = originX;
            foreach (var cell in cells)
            {
                elements.Add(new QuickLookRectangle(cell.X, y, cell.Width, height, cell.Fill, "#808080", 0.5));
                foreach (var line in cell.Lines)
                {
                    elements.Add(line with { X = cell.X + line.X, Y = y + line.Y });
                }
            }

            y += height;
        }
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
}
