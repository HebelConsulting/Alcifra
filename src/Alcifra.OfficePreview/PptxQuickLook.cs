using System.Globalization;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

/// <summary>
/// Reads .pptx (PresentationML) into quick-look slide pages: shape positions (placeholder geometry inherited from
/// the slide layout and master), text boxes with run formatting, solid fills and outlines, pictures, simple tables
/// and the slide background. Animations, charts and SmartArt are out of the contract (ADR 1269 §3).
/// </summary>
internal static class PptxQuickLook
{
    private const double EmuPerPoint = 12700;

    public static QuickLookDocument? Parse(byte[] bytes, ITextMeasurer measurer, QuickLookOptions options)
    {
        using var package = QuickLookPackage.Open(bytes, options);
        if (package is null)
        {
            return null;
        }

        var presentation = package.ReadXml("ppt/presentation.xml");
        if (presentation?.Root is not { } root)
        {
            return null;
        }

        var slideWidth = Emu(root.Child("sldSz")?.AttributeValue("cx")) ?? 960;
        var slideHeight = Emu(root.Child("sldSz")?.AttributeValue("cy")) ?? 540;
        var relationships = package.Relationships("ppt/presentation.xml");
        var slides = new List<QuickLookPage>();
        var truncated = false;
        foreach (var slideId in root.Child("sldIdLst")?.Children("sldId") ?? [])
        {
            if (slides.Count >= options.MaxPages)
            {
                truncated = true;
                break;
            }

            var relationshipId = slideId.AttributeValue("id");
            // sldId carries r:id; the local name is "id" too, so prefer the attribute in a non-empty relationship namespace.
            relationshipId = slideId.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.Contains("relationships", StringComparison.Ordinal))?.Value
                ?? relationshipId;
            if (relationshipId is null || !relationships.TryGetValue(relationshipId, out var target))
            {
                continue;
            }

            var slide = ReadSlide(package, target.Path, slideWidth, slideHeight, measurer, options);
            if (slide is not null)
            {
                slides.Add(new QuickLookPage(slideWidth, slideHeight, slide));
            }
        }

        return slides.Count == 0 ? null : new QuickLookDocument(slides, truncated);
    }

    private static double? Emu(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number / EmuPerPoint : null;

    private static List<QuickLookElement>? ReadSlide(QuickLookPackage package, string slidePath, double slideWidth, double slideHeight,
        ITextMeasurer measurer, QuickLookOptions options)
    {
        var slideXml = package.ReadXml(slidePath);
        var cSld = slideXml?.Root?.Child("cSld");
        if (cSld is null)
        {
            return null;
        }

        var elements = new List<QuickLookElement>();
        var rels = package.Relationships(slidePath);
        var placeholders = new Dictionary<string, (double X, double Y, double W, double H)>();
        var layoutPath = rels.Values.Where(r => r.Type.EndsWith("/slideLayout", StringComparison.Ordinal)).Select(r => r.Path).FirstOrDefault();
        if (layoutPath is not null)
        {
            ReadPlaceholders(package, layoutPath, placeholders);
            var layoutRels = package.Relationships(layoutPath);
            var masterPath = layoutRels.Values.Where(r => r.Type.EndsWith("/slideMaster", StringComparison.Ordinal)).Select(r => r.Path).FirstOrDefault();
            if (masterPath is not null)
            {
                ReadPlaceholders(package, masterPath, placeholders);
            }
        }

        // Background: the slide's own solid fill, if any.
        var background = cSld.Child("bg")?.Child("bgPr")?.Child("solidFill")?.Child("srgbClr")?.AttributeValue("val");
        if (background is not null)
        {
            elements.Add(new QuickLookRectangle(0, 0, slideWidth, slideHeight, Fill: QuickLookColor.FromArgb(background)));
        }

        if (cSld.Child("spTree") is { } tree)
        {
            ReadShapes(tree, elements, placeholders, rels, package, measurer);
        }

        return elements;
    }

    private static void ReadPlaceholders(QuickLookPackage package, string partPath, Dictionary<string, (double X, double Y, double W, double H)> placeholders)
    {
        var xml = package.ReadXml(partPath);
        var tree = xml?.Root?.Child("cSld")?.Child("spTree");
        if (tree is null)
        {
            return;
        }

        foreach (var shape in tree.Children("sp"))
        {
            var placeholder = shape.Child("nvSpPr")?.Child("nvPr")?.Child("ph");
            if (placeholder is null)
            {
                continue;
            }

            var transform = shape.Child("spPr")?.Child("xfrm");
            var geometry = ReadTransform(transform);
            if (geometry is null)
            {
                continue;
            }

            var type = placeholder.AttributeValue("type");
            var index = placeholder.AttributeValue("idx");
            if (type is not null)
            {
                placeholders[$"type:{type}"] = geometry.Value;
            }

            if (index is not null)
            {
                placeholders[$"idx:{index}"] = geometry.Value;
            }
        }
    }

    private static (double X, double Y, double W, double H)? ReadTransform(XElement? transform)
    {
        if (transform is null)
        {
            return null;
        }

        var offset = transform.Child("off");
        var extent = transform.Child("ext");
        var x = Emu(offset?.AttributeValue("x"));
        var y = Emu(offset?.AttributeValue("y"));
        var w = Emu(extent?.AttributeValue("cx"));
        var h = Emu(extent?.AttributeValue("cy"));
        if (x is null || y is null || w is null || h is null)
        {
            return null;
        }

        return (x.Value, y.Value, w.Value, h.Value);
    }

    private static void ReadShapes(XElement container, List<QuickLookElement> elements, IReadOnlyDictionary<string, (double X, double Y, double W, double H)> placeholders,
        IReadOnlyDictionary<string, RelTarget> rels, QuickLookPackage package, ITextMeasurer measurer)
    {
        foreach (var shape in container.Elements())
        {
            switch (shape.Name.LocalName)
            {
                case "sp":
                    ReadShape(shape, elements, placeholders, rels, measurer);
                    break;
                case "pic":
                    ReadPicture(shape, elements, rels, package);
                    break;
                case "graphicFrame":
                    ReadTable(shape, elements, rels, package, measurer);
                    break;
                case "grpSp":
                    ReadShapes(shape, elements, placeholders, rels, package, measurer);
                    break;
            }
        }
    }

    private static void ReadShape(XElement shape, List<QuickLookElement> elements, IReadOnlyDictionary<string, (double X, double Y, double W, double H)> placeholders,
        IReadOnlyDictionary<string, RelTarget> rels, ITextMeasurer measurer)
    {
        var placeholder = shape.Child("nvSpPr")?.Child("nvPr")?.Child("ph");
        var geometry = ReadTransform(shape.Child("spPr")?.Child("xfrm"));
        if (placeholder is not null)
        {
            var type = placeholder.AttributeValue("type");
            var index = placeholder.AttributeValue("idx");
            if (geometry is null || geometry.Value.W <= 0 || geometry.Value.H <= 0)
            {
                if (index is not null && placeholders.TryGetValue($"idx:{index}", out var byIndex))
                {
                    geometry = byIndex;
                }
                else if (type is not null && placeholders.TryGetValue($"type:{type}", out var byType))
                {
                    geometry = byType;
                }
            }
        }

        if (geometry is null || geometry.Value.W <= 1 || geometry.Value.H <= 1)
        {
            return;
        }

        var (x, y, width, height) = geometry.Value;
        var spPr = shape.Child("spPr");
        var fill = QuickLookColor.FromArgb(spPr?.Child("solidFill")?.Child("srgbClr")?.AttributeValue("val"));
        var outline = spPr?.Child("ln");
        var stroke = QuickLookColor.FromArgb(outline?.Child("solidFill")?.Child("srgbClr")?.AttributeValue("val"));
        var strokeWidth = Emu(outline?.AttributeValue("w")) ?? (stroke is null ? 0 : 1);
        if (fill is not null || stroke is not null)
        {
            elements.Add(new QuickLookRectangle(x, y, width, height, fill, stroke, strokeWidth));
        }

        var body = shape.Child("txBody");
        if (body is null)
        {
            return;
        }

        var isTitle = placeholder?.AttributeValue("type") is "title" or "ctrTitle";
        var isSubtitle = placeholder?.AttributeValue("type") is "subTitle";
        var baseSize = isTitle ? 30 : isSubtitle ? 20 : 16;
        var baseStyle = new QuickLookTextStyle(null, baseSize, Bold: isTitle, Color: "#111111");
        var bodyPr = body.Child("bodyPr");
        const double inset = 5.4;
        var textWidth = Math.Max(10, width - 2 * inset);
        var lines = new List<QuickLookTextLine>();
        var cursor = inset;
        foreach (var paragraph in body.Children("p"))
        {
            var runs = ReadParagraph(paragraph, baseStyle, out var alignment);
            var layout = QuickLookText.Layout(runs, x + inset, textWidth, cursor, alignment, measurer, baseSize);
            lines.AddRange(layout.Lines);
            cursor += layout.Height;
        }

        if (lines.Count == 0)
        {
            return;
        }

        var anchor = bodyPr?.AttributeValue("anchor");
        var offset = anchor == "ctr" ? Math.Max(0, (height - cursor) / 2) : anchor == "b" ? Math.Max(0, height - cursor - inset) : 0;
        foreach (var line in lines)
        {
            var shifted = line with { Y = y + line.Y + offset };
            if (shifted.Y <= y + height + 2)
            {
                elements.Add(shifted);
            }
        }
    }

    private static List<(string Text, QuickLookTextStyle Style)> ReadParagraph(XElement paragraph, QuickLookTextStyle baseStyle, out QuickLookAlignment alignment)
    {
        alignment = paragraph.Child("pPr")?.AttributeValue("algn") switch
        {
            "ctr" => QuickLookAlignment.Center,
            "r" => QuickLookAlignment.Right,
            _ => QuickLookAlignment.Left,
        };

        var runs = new List<(string Text, QuickLookTextStyle Style)>();
        foreach (var child in paragraph.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "r":
                    var style = ApplyRunStyle(baseStyle, child.Child("rPr"));
                    var text = child.Child("t")?.Value;
                    if (!string.IsNullOrEmpty(text))
                    {
                        runs.Add((text, style));
                    }

                    break;
                case "br":
                    runs.Add(("\n", baseStyle));
                    break;
                case "fld":
                    if (child.Child("t")?.Value is { Length: > 0 } field)
                    {
                        runs.Add((field, baseStyle));
                    }

                    break;
            }
        }

        return runs;
    }

    private static QuickLookTextStyle ApplyRunStyle(QuickLookTextStyle style, XElement? rPr)
    {
        if (rPr is null)
        {
            return style;
        }

        var size = double.TryParse(rPr.AttributeValue("sz"), NumberStyles.Float, CultureInfo.InvariantCulture, out var hundredths) && hundredths > 0
            ? hundredths / 100
            : (double?)null;
        var color = QuickLookColor.FromArgb(rPr.Child("solidFill")?.Child("srgbClr")?.AttributeValue("val"));
        bool? bold = rPr.AttributeValue("b") is "1" or "true" ? true : rPr.AttributeValue("b") is "0" or "false" ? false : null;
        bool? italic = rPr.AttributeValue("i") is "1" or "true" ? true : rPr.AttributeValue("i") is "0" or "false" ? false : null;
        bool? underline = rPr.AttributeValue("u") is { } u ? u != "none" : null;
        bool? strike = rPr.AttributeValue("strike") is { } strikeValue ? strikeValue != "noStrike" : null;
        return style with
        {
            FontSize = size ?? style.FontSize,
            Color = color ?? style.Color,
            Bold = bold ?? style.Bold,
            Italic = italic ?? style.Italic,
            Underline = underline ?? style.Underline,
            Strikethrough = strike ?? style.Strikethrough,
        };
    }

    private static void ReadPicture(XElement picture, List<QuickLookElement> elements, IReadOnlyDictionary<string, RelTarget> rels, QuickLookPackage package)
    {
        var geometry = ReadTransform(picture.Child("spPr")?.Child("xfrm"));
        var blip = picture.Child("blipFill")?.Child("blip");
        var id = blip?.AttributeValue("embed");
        if (geometry is null || id is null || !rels.TryGetValue(id, out var target))
        {
            return;
        }

        var (x, y, w, h) = geometry.Value;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var image = package.ReadImage(target.Path);
        if (image is not null)
        {
            elements.Add(new QuickLookImage(x, y, w, h, image.Bytes, image.ContentType));
        }
        else
        {
            elements.Add(new QuickLookRectangle(x, y, w, h, Fill: "#F5F5F5", Stroke: "#BBBBBB", StrokeWidth: 0.75));
        }
    }

    private static void ReadTable(XElement frame, List<QuickLookElement> elements, IReadOnlyDictionary<string, RelTarget> rels, QuickLookPackage package, ITextMeasurer measurer)
    {
        var table = frame.Child("graphic")?.Child("graphicData")?.Child("tbl");
        var transform = ReadTransform(frame.Child("xfrm"));
        if (table is null || transform is null)
        {
            return;
        }

        var (startX, startY, _, _) = transform.Value;
        var columnWidths = table.Child("tblGrid")?.Children("gridCol")
            .Select(col => Emu(col.AttributeValue("w")) ?? 60).ToList() ?? [];
        if (columnWidths.Count == 0)
        {
            return;
        }

        var y = startY;
        foreach (var row in table.Children("tr"))
        {
            var rowHeight = Emu(row.AttributeValue("h")) ?? 24;
            var x = startX;
            var column = 0;
            foreach (var cell in row.Children("tc"))
            {
                var width = column < columnWidths.Count ? columnWidths[column] : 60;
                var fill = QuickLookColor.FromArgb(cell.Child("tcPr")?.Child("solidFill")?.Child("srgbClr")?.AttributeValue("val"));
                elements.Add(new QuickLookRectangle(x, y, width, rowHeight, fill, "#808080", 0.5));
                var body = cell.Child("txBody");
                if (body is not null)
                {
                    var baseStyle = new QuickLookTextStyle(null, 12, Color: "#111111");
                    const double inset = 3;
                    var cursor = y + inset;
                    foreach (var paragraph in body.Children("p"))
                    {
                        var runs = ReadParagraph(paragraph, baseStyle, out var alignment);
                        var layout = QuickLookText.Layout(runs, x + inset, Math.Max(5, width - 2 * inset), cursor - y, alignment, measurer, 12);
                        foreach (var line in layout.Lines)
                        {
                            elements.Add(line with { Y = y + line.Y });
                        }

                        cursor += layout.Height;
                    }
                }

                x += width;
                column++;
            }

            y += rowHeight;
        }
    }
}
