using System.Globalization;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

/// <summary>
/// Reads .docx (WordprocessingML) into quick-look pages: paragraphs with run formatting, heading and paragraph
/// styles, alignment, lists, explicit page breaks, inline pictures, sheets of tables, page size/margins, and the
/// header/footer text. Fidelity is "quick look": text boxes, floating shapes, fields, notes, tracked changes,
/// charts and SmartArt are out of the contract (ADR 1269 §3).
/// </summary>
internal static class DocxQuickLook
{
    private const double TwipsPerPoint = 20;
    private const double EmuPerPoint = 12700;
    private static readonly QuickLookTextStyle BaseStyle = new(null, 11, Color: "#111111");

    public static QuickLookDocument? Parse(byte[] bytes, ITextMeasurer measurer, QuickLookOptions options)
    {
        using var package = QuickLookPackage.Open(bytes, options);
        if (package is null)
        {
            return null;
        }

        var documentXml = package.ReadXml("word/document.xml");
        var body = documentXml?.Root?.Child("body");
        if (body is null)
        {
            return null;
        }

        var styles = DocxStyleSet.Load(package);
        var relationships = package.Relationships("word/document.xml");
        var numbering = ReadNumbering(package);
        var geometry = ReadGeometry(body);
        var parser = new DocxParser(package, styles, relationships, numbering, geometry, measurer, options);
        parser.ParseBody(body);
        return parser.Build();
    }

    private static Dictionary<string, List<string>> ReadNumbering(QuickLookPackage package)
    {
        var formats = new Dictionary<string, List<string>>();
        var numbering = package.ReadXml("word/numbering.xml")?.Root;
        if (numbering is null)
        {
            return formats;
        }

        var abstracts = new Dictionary<string, List<string>>();
        foreach (var abstractNum in numbering.Children("abstractNum"))
        {
            var levels = new List<string>();
            foreach (var lvl in abstractNum.Children("lvl"))
            {
                levels.Add(lvl.Child("numFmt")?.AttributeValue("val") ?? "bullet");
            }

            abstracts[abstractNum.AttributeValue("abstractNumId") ?? string.Empty] = levels;
        }

        foreach (var num in numbering.Children("num"))
        {
            var abstractId = num.Child("abstractNumId")?.AttributeValue("val");
            if (abstractId is not null && abstracts.TryGetValue(abstractId, out var levels))
            {
                formats[num.AttributeValue("numId") ?? string.Empty] = levels;
            }
        }

        return formats;
    }

    private static (double Width, double Height, double Left, double Right, double Top, double Bottom) ReadGeometry(XElement body)
    {
        var section = body.Child("sectPr") ?? body.All("sectPr").LastOrDefault();
        double width = 595.28, height = 841.89, left = 56.7, right = 56.7, top = 56.7, bottom = 56.7;
        if (section?.Child("pgSz") is { } size)
        {
            if (double.TryParse(size.AttributeValue("w"), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) && w > 0)
            {
                width = w / TwipsPerPoint;
            }

            if (double.TryParse(size.AttributeValue("h"), NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && h > 0)
            {
                height = h / TwipsPerPoint;
            }
        }

        if (section?.Child("pgMar") is { } margins)
        {
            left = Twips(margins.AttributeValue("left"), left);
            right = Twips(margins.AttributeValue("right"), right);
            top = Twips(margins.AttributeValue("top"), top);
            bottom = Twips(margins.AttributeValue("bottom"), bottom);
        }

        return (width, height, Math.Max(14, left), Math.Max(14, right), Math.Max(14, top), Math.Max(14, bottom));
    }

    private static double Twips(string? value, double fallback) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var twips) && twips >= 0 ? twips / TwipsPerPoint : fallback;

    private sealed class DocxStyleSet
    {
        private readonly Dictionary<string, XElement> _styles = new(StringComparer.Ordinal);
        public QuickLookTextStyle Default { get; private set; } = BaseStyle;

        public static DocxStyleSet Load(QuickLookPackage package)
        {
            var set = new DocxStyleSet();
            var root = package.ReadXml("word/styles.xml")?.Root;
            if (root is null)
            {
                return set;
            }

            if (root.Child("docDefaults")?.Child("rPrDefault")?.Child("rPr") is { } defaults)
            {
                set.Default = ApplyRunProperties(BaseStyle, defaults);
            }

            foreach (var style in root.Children("style"))
            {
                if (style.AttributeValue("styleId") is { Length: > 0 } id)
                {
                    set._styles[id] = style;
                }
            }

            return set;
        }

        public QuickLookTextStyle Resolve(QuickLookTextStyle style, string? styleId, int depth = 0)
        {
            if (string.IsNullOrEmpty(styleId) || depth > 16 || !_styles.TryGetValue(styleId, out var element))
            {
                return style;
            }

            var basedOn = element.Child("basedOn")?.AttributeValue("val");
            var parent = string.IsNullOrEmpty(basedOn) ? style : Resolve(style, basedOn, depth + 1);
            parent = ApplyRunProperties(parent, element.Child("rPr"));
            return IsHeading(element, styleId) is { } level ? Heading(parent, level) : parent;
        }

        public QuickLookAlignment? Alignment(string? styleId)
        {
            if (string.IsNullOrEmpty(styleId) || !_styles.TryGetValue(styleId, out var element))
            {
                return null;
            }

            return ParagraphAlignment(element.Child("pPr"));
        }

        private static int? IsHeading(XElement element, string styleId)
        {
            var name = element.Child("name")?.AttributeValue("val") ?? styleId;
            for (var level = 1; level <= 6; level++)
            {
                if (name.Contains($"Heading {level}", StringComparison.OrdinalIgnoreCase) || styleId.Contains($"Heading{level}", StringComparison.OrdinalIgnoreCase))
                {
                    return level;
                }
            }

            return name.Contains("Title", StringComparison.OrdinalIgnoreCase) && !name.Contains("Subtitle", StringComparison.OrdinalIgnoreCase) ? 0 : null;
        }

        private static QuickLookTextStyle Heading(QuickLookTextStyle style, int level) => style with
        {
            Bold = true,
            FontSize = level switch { 0 => 22, 1 => 18, 2 => 15, 3 => 13, _ => 12 },
            Color = "#111111",
        };
    }

    private sealed class DocxParser(
        QuickLookPackage package,
        DocxStyleSet styles,
        IReadOnlyDictionary<string, RelTarget> relationships,
        IReadOnlyDictionary<string, List<string>> numbering,
        (double Width, double Height, double Left, double Right, double Top, double Bottom) geometry,
        ITextMeasurer measurer,
        QuickLookOptions options)
    {
        private readonly QuickLookPageBuilder _builder = new(geometry.Width, geometry.Height, options, geometry.Left, geometry.Right, geometry.Top, geometry.Bottom);
        private readonly Dictionary<(string NumId, int Level), int> _listCounters = [];
        private int _cells;

        public QuickLookDocument Build()
        {
            AddHeaderFooter();
            return _builder.Build();
        }

        public void ParseBody(XElement body)
        {
            foreach (var element in body.Elements())
            {
                if (_builder.Truncated)
                {
                    break;
                }

                switch (element.Name.LocalName)
                {
                    case "p":
                        Paragraph(element);
                        break;
                    case "tbl":
                        Table(element);
                        break;
                    case "sdt":
                        if (element.Child("sdtContent") is { } content)
                        {
                            ParseBody(content);
                        }

                        break;
                }
            }
        }

        private void AddHeaderFooter()
        {
            string? headerPath = null, footerPath = null;
            foreach (var rel in relationships.Values)
            {
                if (rel.Type.EndsWith("/header", StringComparison.Ordinal))
                {
                    headerPath ??= rel.Path;
                }
                else if (rel.Type.EndsWith("/footer", StringComparison.Ordinal))
                {
                    footerPath ??= rel.Path;
                }
            }

            if (headerPath is not null && package.ReadXml(headerPath)?.Root is { } header && FirstText(header) is { Length: > 0 } headerText)
            {
                var style = new QuickLookTextStyle(null, 8, Color: "#777777");
                foreach (var line in QuickLookText.Layout([(headerText, style)], geometry.Left, _builder.ContentWidth, 0, QuickLookAlignment.Left, measurer, 8).Lines)
                {
                    _builder.AddPageExtra(line with { Y = 24 + line.Y });
                }
            }

            if (footerPath is not null && package.ReadXml(footerPath)?.Root is { } footer && FirstText(footer) is { Length: > 0 } footerText)
            {
                var style = new QuickLookTextStyle(null, 8, Color: "#777777");
                foreach (var line in QuickLookText.Layout([(footerText, style)], geometry.Left, _builder.ContentWidth, 0, QuickLookAlignment.Left, measurer, 8).Lines)
                {
                    _builder.AddPageExtra(line with { Y = geometry.Height - 28 + line.Y });
                }
            }
        }

        private static string? FirstText(XElement root) => root.All("p").Select(p => p.WordText().Trim()).FirstOrDefault(t => t.Length > 0);

        private void Paragraph(XElement paragraph)
        {
            var pPr = paragraph.Child("pPr");
            var styleId = pPr?.Child("pStyle")?.AttributeValue("val");
            var style = styles.Resolve(styles.Default, styleId);
            var alignment = ParagraphAlignment(pPr) ?? styles.Alignment(styleId) ?? QuickLookAlignment.Left;
            var numPr = pPr?.Child("numPr");
            var indent = Twips(pPr?.Child("ind")?.AttributeValue("left"), 0);
            if (pPr?.Child("pageBreakBefore") is { } before && before.AttributeValue("val") is not ("0" or "false"))
            {
                _builder.NewPage();
            }

            var pieces = ReadPieces(paragraph, style);
            var marker = string.Empty;
            if (numPr?.Child("numId")?.AttributeValue("val") is { Length: > 0 } numId && numId != "0")
            {
                var level = int.TryParse(numPr.Child("ilvl")?.AttributeValue("val"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0;
                marker = ListMarker(numId, level);
                indent += 18 + level * 18;
            }

            var x = geometry.Left + indent;
            var width = Math.Max(20, _builder.ContentWidth - indent);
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
                if (marker.Length > 0 && runs.Count > 0)
                {
                    var withMarker = new List<(string Text, QuickLookTextStyle Style)> { (marker, runs[0].Style with { Bold = false }) };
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

        private string ListMarker(string numId, int level)
        {
            var format = numbering.TryGetValue(numId, out var levels) && level < levels.Count ? levels[level] : "bullet";
            if (format is "bullet" or "none")
            {
                return level == 0 ? "• " : "◦ ";
            }

            var key = (numId, level);
            var next = _listCounters.TryGetValue(key, out var count) ? count + 1 : 1;
            _listCounters[key] = next;
            return $"{next}. ";
        }

        private readonly record struct Piece(List<(string Text, QuickLookTextStyle Style)> Runs, DocxImage? Image = null, bool PageBreak = false);

        private sealed record DocxImage(double Width, double Height, byte[]? Bytes, string ContentType);

        private List<Piece> ReadPieces(XElement paragraph, QuickLookTextStyle paragraphStyle)
        {
            var pieces = new List<Piece>();
            var runs = new List<(string Text, QuickLookTextStyle Style)>();
            void FlushRuns()
            {
                if (runs.Count > 0)
                {
                    pieces.Add(new Piece(runs));
                    runs = [];
                }
            }

            void Walk(XElement container)
            {
                foreach (var child in container.Elements())
                {
                    switch (child.Name.LocalName)
                    {
                        case "r":
                            ReadRun(child, paragraphStyle, runs, () => FlushRuns(), () => pieces.Add(new Piece([], PageBreak: true)), image => { FlushRuns(); pieces.Add(new Piece([], Image: image)); });
                            break;
                        case "hyperlink" or "ins" or "smartTag" or "sdt" or "sdtContent" or "fldSimple":
                            Walk(child);
                            break;
                        case "sdtPr" or "del" or "pPr" or "bookmarkStart" or "bookmarkEnd" or "commentRangeStart" or "commentRangeEnd":
                            break;
                    }
                }
            }

            Walk(paragraph);
            FlushRuns();
            return pieces;
        }

        private void ReadRun(XElement run, QuickLookTextStyle baseStyle, List<(string Text, QuickLookTextStyle Style)> runs,
            Action flush, Action pageBreak, Action<DocxImage> image)
        {
            // Precedence: paragraph style < character style < direct run formatting.
            var style = styles.Resolve(baseStyle, run.Child("rPr")?.Child("rStyle")?.AttributeValue("val"));
            style = ApplyRunProperties(style, run.Child("rPr"));
            var text = new System.Text.StringBuilder();
            void FlushText()
            {
                if (text.Length > 0)
                {
                    runs.Add((text.ToString(), style));
                    text.Clear();
                }
            }

            foreach (var child in run.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "t":
                        text.Append(child.Value);
                        break;
                    case "tab":
                        text.Append("    ");
                        break;
                    case "br":
                        if (child.AttributeValue("type") is "page")
                        {
                            FlushText();
                            flush();
                            pageBreak();
                        }
                        else
                        {
                            text.Append('\n');
                        }

                        break;
                    case "cr":
                        text.Append('\n');
                        break;
                    case "noBreakHyphen":
                        text.Append('-');
                        break;
                    case "drawing" or "pict":
                        if (ReadImage(child) is { } found)
                        {
                            FlushText();
                            flush();
                            image(found);
                        }

                        break;
                }
            }

            FlushText();
        }

        private DocxImage? ReadImage(XElement drawing)
        {
            var extent = drawing.All("extent").FirstOrDefault();
            double width = 0, height = 0;
            if (extent is not null)
            {
                width = double.TryParse(extent.AttributeValue("cx"), NumberStyles.Float, CultureInfo.InvariantCulture, out var cx) ? cx / EmuPerPoint : 0;
                height = double.TryParse(extent.AttributeValue("cy"), NumberStyles.Float, CultureInfo.InvariantCulture, out var cy) ? cy / EmuPerPoint : 0;
            }

            var blip = drawing.All("blip").FirstOrDefault();
            var id = blip?.AttributeValue("embed") ?? drawing.All("imagedata").FirstOrDefault()?.AttributeValue("id");
            if (id is null || !relationships.TryGetValue(id, out var target))
            {
                return null;
            }

            var media = package.ReadImage(target.Path);
            if (width <= 0 || height <= 0)
            {
                width = 160;
                height = 120;
            }

            return new DocxImage(width, height, media?.Bytes, media?.ContentType ?? "application/octet-stream");
        }

        private void PlaceImage(DocxImage image, double x, double width)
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
            var grid = table.Child("tblGrid")?.Children("gridCol").Select(col => Twips(col.AttributeValue("w"), 72)).ToList() ?? [];
            var rows = table.Children("tr").ToList();
            if (rows.Count == 0)
            {
                return;
            }

            var maxColumns = Math.Max(grid.Count, rows.Max(r => r.Children("tc").Sum(tc => Math.Max(1, Span(tc)))));
            if (grid.Count == 0)
            {
                grid = Enumerable.Repeat(_builder.ContentWidth / Math.Max(1, maxColumns), maxColumns).ToList();
            }
            else if (grid.Count < maxColumns)
            {
                grid.AddRange(Enumerable.Repeat(72.0, maxColumns - grid.Count));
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

                var cells = new List<(int Column, int Span, XElement Cell)>();
                var column = 0;
                foreach (var cell in row.Children("tc"))
                {
                    if (column >= maxColumns)
                    {
                        break;
                    }

                    var span = Math.Min(Span(cell), maxColumns - column);
                    cells.Add((column, span, cell));
                    column += span;
                }

                // Lay the cells out first, so the row's height is the tallest cell.
                var laid = new List<(int Column, int Span, double Width, double Height, string? Fill, List<QuickLookTextLine> Lines, bool Continue)>();
                var rowHeight = 16.0;
                foreach (var (col, span, cell) in cells)
                {
                    var width = grid.Skip(col).Take(span).Sum();
                    var tcPr = cell.Child("tcPr");
                    var fill = tcPr?.Child("shd") is { } shading && shading.AttributeValue("fill") is { } fillValue && fillValue != "auto"
                        ? QuickLookColor.FromArgb(fillValue)
                        : null;
                    var merge = tcPr?.Child("vMerge");
                    var isContinue = merge is not null && merge.AttributeValue("val") != "restart";
                    var lines = new List<QuickLookTextLine>();
                    var height = 2 * padding;
                    if (!isContinue)
                    {
                        foreach (var paragraph in cell.Children("p"))
                        {
                            var pStyleId = paragraph.Child("pPr")?.Child("pStyle")?.AttributeValue("val");
                            var style = styles.Resolve(styles.Default, pStyleId);
                            var alignment = ParagraphAlignment(paragraph.Child("pPr")) ?? styles.Alignment(pStyleId) ?? QuickLookAlignment.Left;
                            var runs = CollectRuns(paragraph, style);
                            var layout = QuickLookText.Layout(runs, padding + 2, Math.Max(10, width - 2 * padding - 2), padding, alignment, measurer, style.FontSize);
                            lines.AddRange(layout.Lines);
                            height += layout.Height + 2;
                        }
                    }

                    rowHeight = Math.Max(rowHeight, Math.Min(400, height));
                    laid.Add((col, span, width, height, fill, lines, isContinue));
                }

                if (!_builder.EnsureSpace(rowHeight))
                {
                    return;
                }

                var y = _builder.CursorY;
                foreach (var (col, span, width, _, fill, lines, _) in laid)
                {
                    var x = geometry.Left + grid.Take(col).Sum();
                    _builder.Add(new QuickLookRectangle(x, y, width, rowHeight, Fill: fill, Stroke: "#808080", StrokeWidth: 0.6));
                    foreach (var line in lines)
                    {
                        _builder.Add(line with { X = x + line.X, Y = y + line.Y });
                    }

                    _cells++;
                }

                _builder.CursorY += rowHeight;
            }

            _builder.CursorY += 4;
        }

        private int Span(XElement cell)
        {
            var gridSpan = cell.Child("tcPr")?.Child("gridSpan")?.AttributeValue("val");
            return int.TryParse(gridSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var span) && span > 0 ? span : 1;
        }

        private List<(string Text, QuickLookTextStyle Style)> CollectRuns(XElement paragraph, QuickLookTextStyle paragraphStyle)
        {
            var runs = new List<(string Text, QuickLookTextStyle Style)>();
            foreach (var run in paragraph.All("r"))
            {
                // Skip runs inside a nested paragraph (rare, e.g. textbox inside a cell).
                if (run.Ancestors().TakeWhile(a => a != paragraph).Any(a => a.Name.LocalName == "p"))
                {
                    continue;
                }

                var style = ApplyRunProperties(paragraphStyle, run.Child("rPr"));
                var text = string.Concat(run.Elements().Where(c => c.Name.LocalName is "t" or "tab" or "noBreakHyphen")
                    .Select(c => c.Name.LocalName == "t" ? c.Value : c.Name.LocalName == "tab" ? "    " : "-"));
                if (text.Length > 0)
                {
                    runs.Add((text, style));
                }
            }

            return runs;
        }
    }

    private static QuickLookAlignment? ParagraphAlignment(XElement? pPr) => pPr?.Child("jc")?.AttributeValue("val") switch
    {
        "center" => QuickLookAlignment.Center,
        "right" or "end" => QuickLookAlignment.Right,
        "left" or "start" or "both" => QuickLookAlignment.Left,
        _ => null,
    };

    private static bool OnOff(XElement? element) => element is not null && element.AttributeValue("val") is not ("0" or "false");

    private static QuickLookTextStyle ApplyRunProperties(QuickLookTextStyle style, XElement? rPr)
    {
        if (rPr is null)
        {
            return style;
        }

        bool? bold = rPr.Child("b") is { } b ? OnOff(b) : null;
        bool? italic = rPr.Child("i") is { } i ? OnOff(i) : null;
        bool? underline = rPr.Child("u") is { } u ? u.AttributeValue("val") != "none" : null;
        bool? strike = rPr.Child("strike") is { } s ? OnOff(s) : rPr.Child("dstrike") is { } ds ? OnOff(ds) : null;
        var size = double.TryParse(rPr.Child("sz")?.AttributeValue("val"), NumberStyles.Float, CultureInfo.InvariantCulture, out var halfPoints) && halfPoints > 0 ? halfPoints / 2 : (double?)null;
        var color = QuickLookColor.FromArgb(rPr.Child("color")?.AttributeValue("val"));
        var highlight = QuickLookColor.FromName(rPr.Child("highlight")?.AttributeValue("val"))
            ?? (rPr.Child("shd")?.AttributeValue("fill") is { } shd && shd != "auto" ? QuickLookColor.FromArgb(shd) : null);
        var font = rPr.Child("rFonts")?.AttributeValue("ascii") ?? rPr.Child("rFonts")?.AttributeValue("hAnsi");

        return style with
        {
            FontFamily = font ?? style.FontFamily,
            FontSize = size ?? style.FontSize,
            Bold = bold ?? style.Bold,
            Italic = italic ?? style.Italic,
            Underline = underline ?? style.Underline,
            Strikethrough = strike ?? style.Strikethrough,
            Color = color ?? style.Color,
            Highlight = highlight ?? style.Highlight,
        };
    }
}
