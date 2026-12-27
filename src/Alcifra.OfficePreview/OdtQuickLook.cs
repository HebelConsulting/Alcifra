using System.Globalization;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

/// <summary>
/// Reads .odt (OpenDocument text) into quick-look pages with the same fidelity contract as .docx (ADR 1269 §3):
/// paragraphs/headings with span formatting, alignment, lists, explicit and style page breaks, inline frames
/// (pictures), tables, page geometry, header/footer text where stored. Text boxes, notes, fields, tracked changes
/// and charts are out of the contract.
/// </summary>
internal static class OdtQuickLook
{
    public static QuickLookDocument? Parse(byte[] bytes, ITextMeasurer measurer, QuickLookOptions options)
    {
        using var package = QuickLookPackage.Open(bytes, options);
        if (package is null)
        {
            return null;
        }

        var content = package.ReadXml("content.xml");
        var textRoot = content?.Root?.All("text").FirstOrDefault();
        if (textRoot is null)
        {
            return null;
        }

        var styles = OdfStyleSet.Load(package);
        var geometry = ReadGeometry(package);
        var parser = new OdtParser(package, styles, geometry, measurer, options);
        parser.ParseBlocks(textRoot);
        return parser.Build();
    }

    private static (double Width, double Height, double Left, double Right, double Top, double Bottom) ReadGeometry(QuickLookPackage package)
    {
        double width = 595.28, height = 841.89, left = 56.7, right = 56.7, top = 56.7, bottom = 56.7;
        var properties = package.ReadXml("styles.xml")?.Root?.All("page-layout-properties").FirstOrDefault()
            ?? package.ReadXml("content.xml")?.Root?.All("page-layout-properties").FirstOrDefault();
        if (properties is not null)
        {
            width = OdfStyleSet.Length(properties.AttributeValue("page-width")) ?? width;
            height = OdfStyleSet.Length(properties.AttributeValue("page-height")) ?? height;
            left = OdfStyleSet.Length(properties.AttributeValue("margin-left")) ?? left;
            right = OdfStyleSet.Length(properties.AttributeValue("margin-right")) ?? right;
            top = OdfStyleSet.Length(properties.AttributeValue("margin-top")) ?? top;
            bottom = OdfStyleSet.Length(properties.AttributeValue("margin-bottom")) ?? bottom;
        }

        return (width, height, Math.Max(14, left), Math.Max(14, right), Math.Max(14, top), Math.Max(14, bottom));
    }

    private sealed class OdtParser(
        QuickLookPackage package,
        OdfStyleSet styles,
        (double Width, double Height, double Left, double Right, double Top, double Bottom) geometry,
        ITextMeasurer measurer,
        QuickLookOptions options)
    {
        private readonly QuickLookPageBuilder _builder = new(geometry.Width, geometry.Height, options, geometry.Left, geometry.Right, geometry.Top, geometry.Bottom);
        private int _cells;

        public QuickLookDocument Build() => _builder.Build();

        public void ParseBlocks(XElement container)
        {
            foreach (var element in container.Elements())
            {
                if (_builder.Truncated)
                {
                    return;
                }

                switch (element.Name.LocalName)
                {
                    case "p":
                        Paragraph(element);
                        break;
                    case "h":
                        Heading(element);
                        break;
                    case "list":
                        List(element, 0);
                        break;
                    case "table":
                        Table(element);
                        break;
                    case "section" or "list-item" or "list-header":
                        ParseBlocks(element);
                        break;
                    case "frame":
                        if (ReadImage(element) is { } image)
                        {
                            PlaceImage(image, geometry.Left, _builder.ContentWidth);
                        }

                        break;
                }
            }
        }

        private static QuickLookTextStyle TextStyle(OdfResolved resolved, double defaultSize) => new(
            null,
            resolved.FontSize ?? defaultSize,
            resolved.Bold,
            resolved.Italic,
            resolved.Underline,
            resolved.Strike,
            resolved.Color ?? "#111111",
            resolved.TextBackground);

        private void Paragraph(XElement paragraph, string? marker = null, double extraIndent = 0)
        {
            marker ??= string.Empty;
            var resolved = styles.Resolve(paragraph.AttributeValue("style-name"));
            if (resolved.BreakBefore)
            {
                _builder.NewPage();
            }

            var style = TextStyle(resolved, 11);
            var x = geometry.Left + (resolved.MarginLeft ?? 0) + extraIndent;
            var width = Math.Max(20, _builder.ContentWidth - (resolved.MarginLeft ?? 0) - extraIndent);
            Flow(ReadPieces(paragraph, style), x, width, resolved.Alignment ?? QuickLookAlignment.Left, marker, style);
        }

        private void Heading(XElement heading)
        {
            var resolved = styles.Resolve(heading.AttributeValue("style-name"));
            var level = int.TryParse(heading.AttributeValue("outline-level"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 1;
            var style = TextStyle(resolved, level switch { 1 => 18, 2 => 15, 3 => 13, _ => 12 }) with
            {
                Bold = true,
                FontSize = resolved.FontSize ?? level switch { 1 => 18, 2 => 15, 3 => 13, _ => 12 },
            };
            if (resolved.BreakBefore)
            {
                _builder.NewPage();
            }

            Flow(ReadPieces(heading, style), geometry.Left, _builder.ContentWidth, resolved.Alignment ?? QuickLookAlignment.Left, string.Empty, style);
        }

        private void Flow(List<OdtPiece> pieces, double x, double width, QuickLookAlignment alignment, string marker, QuickLookTextStyle style)
        {
            foreach (var piece in pieces)
            {
                if (_builder.Truncated)
                {
                    return;
                }

                if (piece.PageBreak)
                {
                    _builder.NewPage();
                    continue;
                }

                if (piece.Image is { } image)
                {
                    PlaceImage(image, x, width);
                    continue;
                }

                if (piece.Runs.Count == 0)
                {
                    continue;
                }

                var runs = piece.Runs;
                if (marker.Length > 0)
                {
                    var withMarker = new List<(string Text, QuickLookTextStyle Style)> { (marker, style with { Bold = false }) };
                    withMarker.AddRange(runs);
                    runs = withMarker;
                    marker = string.Empty;
                }

                var layout = QuickLookText.Layout(runs, x, width, 0, alignment, measurer, style.FontSize);
                if (!_builder.EnsureSpace(layout.Height))
                {
                    return;
                }

                foreach (var line in layout.Lines)
                {
                    _builder.Add(line with { Y = _builder.CursorY + line.Y });
                }

                _builder.CursorY += layout.Height;
            }

            _builder.CursorY += 3;
        }

        private void List(XElement list, int level)
        {
            var marker = level == 0 ? "• " : "◦ ";
            foreach (var item in list.Children("list-item"))
            {
                if (_builder.Truncated)
                {
                    return;
                }

                foreach (var child in item.Elements())
                {
                    switch (child.Name.LocalName)
                    {
                        case "p":
                            Paragraph(child, marker, 18 + level * 18);
                            marker = level == 0 ? "• " : "◦ ";
                            break;
                        case "h":
                            Heading(child);
                            break;
                        case "list":
                            List(child, level + 1);
                            break;
                    }
                }
            }
        }

        private sealed record OdtImage(double Width, double Height, byte[]? Bytes, string ContentType);

        private sealed record OdtPiece(List<(string Text, QuickLookTextStyle Style)> Runs, OdtImage? Image = null, bool PageBreak = false);

        private List<OdtPiece> ReadPieces(XElement paragraph, QuickLookTextStyle baseStyle)
        {
            var pieces = new List<OdtPiece>();
            var runs = new List<(string Text, QuickLookTextStyle Style)>();
            var buffer = new System.Text.StringBuilder();
            var style = baseStyle;

            void FlushBuffer()
            {
                var text = buffer.ToString();
                buffer.Clear();
                if (text.Length == 0)
                {
                    return;
                }

                if (runs.Count > 0 && Equals(runs[^1].Style, style))
                {
                    runs[^1] = (runs[^1].Text + text, style);
                }
                else
                {
                    runs.Add((text, style));
                }
            }

            void FlushRuns()
            {
                FlushBuffer();
                if (runs.Count > 0)
                {
                    pieces.Add(new OdtPiece(runs));
                    runs = [];
                }
            }

            void Walk(XElement container, QuickLookTextStyle current)
            {
                var previous = style;
                style = current;
                foreach (var node in container.Nodes())
                {
                    if (node is XText text)
                    {
                        buffer.Append(NormalizeText(text.Value));
                        continue;
                    }

                    if (node is not XElement element)
                    {
                        continue;
                    }

                    switch (element.Name.LocalName)
                    {
                        case "span" or "a" or "link":
                            FlushBuffer();
                            var spanStyle = element.Name.LocalName == "span"
                                ? WithSpan(style, styles.Resolve(element.AttributeValue("style-name")))
                                : style;
                            Walk(element, spanStyle);
                            break;
                        case "s":
                            var count = int.TryParse(element.AttributeValue("c"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var spaces) ? spaces : 1;
                            buffer.Append(' ', Math.Clamp(count, 1, 64));
                            break;
                        case "tab":
                            buffer.Append("    ");
                            break;
                        case "line-break":
                            buffer.Append('\n');
                            break;
                        case "soft-page-break":
                            FlushRuns();
                            pieces.Add(new OdtPiece([], PageBreak: true));
                            break;
                        case "frame":
                            FlushRuns();
                            if (ReadImage(element) is { } image)
                            {
                                pieces.Add(new OdtPiece([], Image: image));
                            }

                            break;
                    }
                }

                // Flush while the span's style is still current; restoring first would tag its text with the outer style.
                FlushBuffer();
                style = previous;
            }

            Walk(paragraph, baseStyle);
            FlushRuns();
            return pieces;
        }

        private static QuickLookTextStyle WithSpan(QuickLookTextStyle style, OdfResolved span) => style with
        {
            Bold = style.Bold || span.Bold,
            Italic = style.Italic || span.Italic,
            Underline = style.Underline || span.Underline,
            Strikethrough = style.Strikethrough || span.Strike,
            FontSize = span.FontSize ?? style.FontSize,
            Color = span.Color ?? style.Color,
            Highlight = span.TextBackground ?? style.Highlight,
        };

        private static string NormalizeText(string value)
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

        private OdtImage? ReadImage(XElement frame)
        {
            var image = frame.Child("image");
            var href = image?.AttributeValue("href");
            if (string.IsNullOrEmpty(href))
            {
                return null;
            }

            var width = OdfStyleSet.Length(frame.AttributeValue("width")) ?? 160;
            var height = OdfStyleSet.Length(frame.AttributeValue("height")) ?? 120;
            var path = href.StartsWith('/') ? href.TrimStart('/') : href;
            var media = package.ReadImage(QuickLookPackage.Normalize(path));
            return new OdtImage(width, height, media?.Bytes, media?.ContentType ?? "application/octet-stream");
        }

        private void PlaceImage(OdtImage image, double x, double width)
        {
            var w = Math.Min(image.Width, width);
            var h = image.Width > 0 ? image.Height * (w / image.Width) : image.Height;
            if (!_builder.EnsureSpace(h + 4))
            {
                return;
            }

            var left = x + Math.Max(0, (width - w) / 2);
            if (image.Bytes is not null)
            {
                _builder.Add(new QuickLookImage(left, _builder.CursorY, w, h, image.Bytes, image.ContentType));
            }
            else
            {
                _builder.Add(new QuickLookRectangle(left, _builder.CursorY, w, h, Fill: "#F5F5F5", Stroke: "#BBBBBB", StrokeWidth: 0.75));
            }

            _builder.CursorY += h + 4;
        }

        private void Table(XElement table)
        {
            var grid = new List<double>();
            foreach (var column in table.Descendants().Where(e => e.Name.LocalName == "table-column"
                         && (e.Parent == table || e.Parent?.Name.LocalName is "table-columns" or "table-header-columns")))
            {
                var repeat = Math.Clamp(ParseInt(column.AttributeValue("number-columns-repeated"), 1), 1, 100);
                var width = styles.Resolve(column.AttributeValue("style-name")).ColumnWidth ?? 0;
                for (var i = 0; i < repeat && grid.Count < 100; i++)
                {
                    grid.Add(width);
                }
            }

            var rows = new List<XElement>();
            foreach (var element in table.Elements())
            {
                if (element.Name.LocalName == "table-row")
                {
                    rows.Add(element);
                }
                else if (element.Name.LocalName is "table-header-rows" or "table-rows")
                {
                    rows.AddRange(element.Children("table-row"));
                }
            }

            if (rows.Count == 0)
            {
                return;
            }

            var maxColumns = Math.Max(grid.Count, 1);
            if (grid.Count == 0 || grid.All(w => w <= 0))
            {
                grid = Enumerable.Repeat(_builder.ContentWidth / maxColumns, maxColumns).ToList();
            }
            else
            {
                var specified = grid.Where(w => w > 0).DefaultIfEmpty(60).Average();
                grid = grid.Select(w => w > 0 ? w : specified).ToList();
            }

            var total = grid.Sum();
            if (total > _builder.ContentWidth)
            {
                var scale = _builder.ContentWidth / total;
                grid = grid.Select(w => w * scale).ToList();
            }

            const double padding = 3;
            foreach (var row in rows)
            {
                if (_builder.Truncated || _cells > options.MaxCells)
                {
                    return;
                }

                var rowStyle = styles.Resolve(row.AttributeValue("style-name"));
                var cells = new List<(int Column, int Span, XElement Cell, double Width, double Height, string? Fill, List<QuickLookTextLine> Lines)>();
                var column = 0;
                var rowHeight = Math.Max(16, rowStyle.RowHeight ?? 0);
                foreach (var cell in row.Elements())
                {
                    if (cell.Name.LocalName == "covered-table-cell")
                    {
                        column += Math.Clamp(ParseInt(cell.AttributeValue("number-columns-repeated"), 1), 1, 100);
                        continue;
                    }

                    if (cell.Name.LocalName != "table-cell")
                    {
                        continue;
                    }

                    var repeat = Math.Clamp(ParseInt(cell.AttributeValue("number-columns-repeated"), 1), 1, 100);
                    var span = Math.Clamp(ParseInt(cell.AttributeValue("number-columns-spanned"), 1), 1, 100);
                    var resolved = styles.Resolve(cell.AttributeValue("style-name"));
                    var cellStyle = TextStyle(resolved, 11);
                    var lines = new List<QuickLookTextLine>();
                    var height = 2 * padding;
                    foreach (var paragraph in cell.Children("p").Concat(cell.Children("h")))
                    {
                        var runs = CollectRuns(paragraph, cellStyle);
                        if (runs.Count == 0)
                        {
                            continue;
                        }

                        var cellWidth = grid.Skip(Math.Min(column, grid.Count - 1)).Take(span).Sum();
                        var alignment = resolved.Alignment ?? QuickLookAlignment.Left;
                        var layout = QuickLookText.Layout(runs, padding + 2, Math.Max(10, cellWidth - 2 * padding - 2), padding, alignment, measurer, cellStyle.FontSize);
                        lines.AddRange(layout.Lines);
                        height += layout.Height + 2;
                    }

                    var hasContent = lines.Count > 0 || span > 1;
                    if (!hasContent && repeat > 1)
                    {
                        column += repeat;
                        continue;
                    }

                    var copies = Math.Min(repeat, Math.Max(1, maxColumns - column));
                    for (var i = 0; i < copies && column < maxColumns; i++, column++)
                    {
                        var width = grid.Skip(column).Take(Math.Min(span, grid.Count - column)).Sum();
                        cells.Add((column, span, cell, width, height, resolved.Fill, lines));
                    }

                    column += span - 1;
                }

                foreach (var item in cells)
                {
                    rowHeight = Math.Max(rowHeight, Math.Min(400, item.Height));
                }

                if (!_builder.EnsureSpace(rowHeight))
                {
                    return;
                }

                var y = _builder.CursorY;
                foreach (var item in cells)
                {
                    var x = geometry.Left + grid.Take(item.Column).Sum();
                    _builder.Add(new QuickLookRectangle(x, y, item.Width, rowHeight, Fill: item.Fill, Stroke: "#808080", StrokeWidth: 0.6));
                    foreach (var line in item.Lines)
                    {
                        _builder.Add(line with { X = x + line.X, Y = y + line.Y });
                    }

                    _cells++;
                }

                _builder.CursorY += rowHeight;
            }

            _builder.CursorY += 4;
        }

        private List<(string Text, QuickLookTextStyle Style)> CollectRuns(XElement paragraph, QuickLookTextStyle baseStyle)
        {
            var pieces = ReadPieces(paragraph, baseStyle);
            var runs = new List<(string Text, QuickLookTextStyle Style)>();
            foreach (var piece in pieces.Where(p => p.Runs.Count > 0))
            {
                runs.AddRange(piece.Runs);
            }

            if (runs.Count > 0)
            {
                var first = runs[0];
                runs[0] = (first.Text.TrimStart(), first.Style);
                var last = runs[^1];
                runs[^1] = (last.Text.TrimEnd(), last.Style);
            }

            return runs;
        }

        private static int ParseInt(string? value, int fallback) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
    }
}
