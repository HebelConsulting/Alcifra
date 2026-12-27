using System.Globalization;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

/// <summary>Reads .xlsx (SpreadsheetML) into sheet models: cached formula values, shared/inline strings, dates, a
/// number-format subset, merges, column widths, row heights and the basic cell styles.</summary>
internal static class XlsxQuickLook
{
    private sealed record XlsxCellStyle(QuickLookTextStyle Style, string? Fill, QuickLookAlignment? Alignment, string? FormatCode, int NumFmtId);

    private sealed record XlsxStyles(IReadOnlyList<XlsxCellStyle> Cells)
    {
        public static readonly XlsxStyles Default = new([new XlsxCellStyle(new QuickLookTextStyle(null, 10), null, null, null, 0)]);
    }

    public static QuickLookDocument? Parse(byte[] bytes, ITextMeasurer measurer, QuickLookOptions options)
    {
        using var package = QuickLookPackage.Open(bytes, options);
        if (package is null)
        {
            return null;
        }

        var workbook = package.ReadXml("xl/workbook.xml");
        if (workbook?.Root is not { } root)
        {
            return null;
        }

        var relationships = package.Relationships("xl/workbook.xml");
        var sharedStrings = ReadSharedStrings(package, options);
        var styles = ReadStyles(package);
        var date1904 = root.Child("workbookPr")?.AttributeValue("date1904") is "1" or "true";
        var cellBudget = 0;
        var truncated = false;
        var models = new List<SheetModel>();
        foreach (var sheet in root.All("sheet"))
        {
            if (truncated && models.Count >= options.MaxPages)
            {
                break;
            }

            var name = sheet.AttributeValue("name") ?? "Sheet";
            var relationshipId = sheet.AttributeValue("id");
            if (relationshipId is null || !relationships.TryGetValue(relationshipId, out var target))
            {
                continue;
            }

            if (ReadSheet(package, target.Path, name, sharedStrings, styles, date1904, options, ref cellBudget, ref truncated) is { } model)
            {
                models.Add(model);
            }

            if (models.Count >= options.MaxPages)
            {
                truncated = true;
                break;
            }
        }

        if (models.Count == 0)
        {
            return null;
        }

        var document = SpreadsheetRenderer.Render(models, options, measurer);
        return truncated ? new QuickLookDocument(document.Pages, true, document.Title) : document;
    }

    private static List<string> ReadSharedStrings(QuickLookPackage package, QuickLookOptions options)
    {
        var result = new List<string>();
        if (package.ReadXml("xl/sharedStrings.xml")?.Root is not { } root)
        {
            return result;
        }

        foreach (var item in root.Children("si"))
        {
            if (result.Count >= options.MaxCells)
            {
                break;
            }

            result.Add(string.Concat(item.All("t").Select(t => t.Value)));
        }

        return result;
    }

    private static XlsxStyles ReadStyles(QuickLookPackage package)
    {
        if (package.ReadXml("xl/styles.xml")?.Root is not { } root)
        {
            return XlsxStyles.Default;
        }

        var customFormats = new Dictionary<int, string>();
        if (root.Child("numFmts") is { } numFmts)
        {
            foreach (var format in numFmts.Children("numFmt"))
            {
                if (int.TryParse(format.AttributeValue("numFmtId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && format.AttributeValue("formatCode") is { } code)
                {
                    customFormats[id] = code;
                }
            }
        }

        var fonts = new List<QuickLookTextStyle>();
        if (root.Child("fonts") is { } fontsElement)
        {
            foreach (var font in fontsElement.Children("font"))
            {
                var bold = Flag(font.Child("b"));
                var italic = Flag(font.Child("i"));
                var underline = Flag(font.Child("u"));
                var strike = Flag(font.Child("strike"));
                var size = double.TryParse(font.Child("sz")?.AttributeValue("val"), NumberStyles.Float, CultureInfo.InvariantCulture, out var sz) && sz > 0 ? sz : 10;
                var color = QuickLookColor.FromArgb(font.Child("color")?.AttributeValue("rgb"));
                fonts.Add(new QuickLookTextStyle(null, size, bold, italic, underline, strike, color));
            }
        }

        var fills = new List<string?>();
        if (root.Child("fills") is { } fillsElement)
        {
            foreach (var fill in fillsElement.Children("fill"))
            {
                var pattern = fill.Child("patternFill");
                fills.Add(pattern?.AttributeValue("patternType") == "solid"
                    ? QuickLookColor.FromArgb(pattern.Child("fgColor")?.AttributeValue("rgb"))
                    : null);
            }
        }

        var cells = new List<XlsxCellStyle>();
        if (root.Child("cellXfs") is { } xfs)
        {
            foreach (var xf in xfs.Children("xf"))
            {
                var fontId = int.TryParse(xf.AttributeValue("fontId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;
                var fillId = int.TryParse(xf.AttributeValue("fillId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fl) ? fl : 0;
                var numFmtId = int.TryParse(xf.AttributeValue("numFmtId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
                var font = fontId >= 0 && fontId < fonts.Count ? fonts[fontId] : new QuickLookTextStyle(null, 10);
                var fill = fillId >= 0 && fillId < fills.Count ? fills[fillId] : null;
                var alignment = xf.Child("alignment")?.AttributeValue("horizontal") switch
                {
                    "center" or "centerContinuous" => QuickLookAlignment.Center,
                    "right" => QuickLookAlignment.Right,
                    "left" => QuickLookAlignment.Left,
                    _ => (QuickLookAlignment?)null,
                };
                var formatCode = customFormats.TryGetValue(numFmtId, out var custom) ? custom : SpreadsheetFormat.BuiltIn(numFmtId);
                cells.Add(new XlsxCellStyle(font, fill, alignment, formatCode, numFmtId));
            }
        }

        return cells.Count == 0 ? XlsxStyles.Default : new XlsxStyles(cells);
    }

    private static bool Flag(XElement? element) => element is not null && element.AttributeValue("val") is not ("0" or "false");

    private static SheetModel? ReadSheet(QuickLookPackage package, string path, string name, IReadOnlyList<string> sharedStrings,
        XlsxStyles styles, bool date1904, QuickLookOptions options, ref int cellBudget, ref bool truncated)
    {
        var sheetXml = package.ReadXml(path);
        if (sheetXml?.Root is not { } root)
        {
            return null;
        }

        var model = new SheetModel { Name = name };
        foreach (var col in root.Child("cols")?.Children("col") ?? [])
        {
            if (!int.TryParse(col.AttributeValue("min"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var min)
                || !int.TryParse(col.AttributeValue("max"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var max)
                || !double.TryParse(col.AttributeValue("width"), NumberStyles.Float, CultureInfo.InvariantCulture, out var width))
            {
                continue;
            }

            var points = Math.Clamp((width * 7 + 5) * 0.75, 8, 400);
            for (var c = Math.Max(0, min - 1); c <= Math.Min(max - 1, options.MaxSheetColumns - 1); c++)
            {
                model.ColumnWidths[c] = points;
            }
        }

        var sheetData = root.Child("sheetData");
        if (sheetData is not null)
        {
            var nextRow = 0;
            foreach (var row in sheetData.Children("row"))
            {
                if (cellBudget >= options.MaxCells || model.Rows.Count >= options.MaxSheetRows)
                {
                    truncated = true;
                    break;
                }

                var rowIndex = int.TryParse(row.AttributeValue("r"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r - 1 : nextRow;
                if (rowIndex < 0)
                {
                    continue;
                }

                if (rowIndex >= options.MaxSheetRows)
                {
                    truncated = true;
                    break;
                }

                nextRow = rowIndex + 1;
                var sheetRow = model.RowAt(rowIndex);
                if (double.TryParse(row.AttributeValue("ht"), NumberStyles.Float, CultureInfo.InvariantCulture, out var height) && height > 0)
                {
                    sheetRow.Height = height;
                }

                var nextColumn = 0;
                foreach (var c in row.Children("c"))
                {
                    var reference = c.AttributeValue("r");
                    var (_, column) = reference is null ? (rowIndex, nextColumn) : ParseReference(reference);
                    nextColumn = column + 1;
                    if (column < 0 || column >= options.MaxSheetColumns)
                    {
                        truncated = true;
                        continue;
                    }

                    var cell = ReadCell(c, sharedStrings, styles, date1904);
                    if (cell is null)
                    {
                        continue;
                    }

                    sheetRow.Cells[column] = cell;
                    model.ColumnCount = Math.Max(model.ColumnCount, column + 1);
                    cellBudget++;
                }
            }
        }

        if (root.Child("mergeCells") is { } mergeCells)
        {
            foreach (var merge in mergeCells.Children("mergeCell"))
            {
                var parts = merge.AttributeValue("ref")?.Split(':');
                if (parts is not { Length: 2 })
                {
                    continue;
                }

                var (row1, col1) = ParseReference(parts[0]);
                var (row2, col2) = ParseReference(parts[1]);
                if (row1 < 0 || col1 < 0 || row2 < row1 || col2 < col1 || row2 >= options.MaxSheetRows || col2 >= options.MaxSheetColumns)
                {
                    continue;
                }

                var anchor = model.RowAt(row1);
                if (!anchor.Cells.TryGetValue(col1, out var cell))
                {
                    cell = new SheetCell();
                    anchor.Cells[col1] = cell;
                }

                cell.ColSpan = Math.Max(cell.ColSpan, col2 - col1 + 1);
                cell.RowSpan = Math.Max(cell.RowSpan, row2 - row1 + 1);
                for (var rr = row1; rr <= row2; rr++)
                {
                    var row = model.RowAt(rr);
                    for (var cc = col1; cc <= col2; cc++)
                    {
                        if (rr == row1 && cc == col1)
                        {
                            continue;
                        }

                        if (!row.Cells.TryGetValue(cc, out var covered))
                        {
                            row.Cells[cc] = new SheetCell { Covered = true };
                        }
                        else
                        {
                            covered.Covered = true;
                        }
                    }
                }

                model.ColumnCount = Math.Max(model.ColumnCount, col2 + 1);
            }
        }

        return model;
    }

    private static SheetCell? ReadCell(XElement c, IReadOnlyList<string> sharedStrings, XlsxStyles styles, bool date1904)
    {
        var type = c.AttributeValue("t");
        var value = c.Child("v")?.Value;
        var styleIndex = int.TryParse(c.AttributeValue("s"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
        var style = styleIndex >= 0 && styleIndex < styles.Cells.Count ? styles.Cells[styleIndex] : styles.Cells[0];
        var cell = new SheetCell { Style = style.Style, Fill = style.Fill, Alignment = style.Alignment };

        switch (type)
        {
            case "s":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < sharedStrings.Count)
                {
                    cell.Text = sharedStrings[index];
                }

                break;
            case "inlineStr":
                cell.Text = c.Child("is")?.WordText() ?? string.Empty;
                break;
            case "str":
                cell.Text = value ?? string.Empty;
                break;
            case "b":
                cell.Text = value is "1" or "true" ? "TRUE" : "FALSE";
                break;
            case "e":
                cell.Text = value ?? string.Empty;
                break;
            case "d":
                cell.Text = SpreadsheetFormat.FormatIsoDate(value ?? string.Empty, withTime: value?.Contains('T') == true);
                break;
            default:
                if (value is null || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    if (value is null && c.Child("is") is { } inline)
                    {
                        cell.Text = inline.WordText();
                    }
                    else
                    {
                        return value is null ? null : cell;
                    }

                    break;
                }

                if (SpreadsheetFormat.IsDateFormat(style.FormatCode, style.NumFmtId))
                {
                    cell.Text = SpreadsheetFormat.FormatDate(number, date1904, SpreadsheetFormat.HasTime(style.FormatCode, style.NumFmtId));
                }
                else
                {
                    cell.Text = SpreadsheetFormat.FormatNumber(number, style.FormatCode);
                    cell.IsNumber = true;
                }

                break;
        }

        return cell.Text.Length == 0 ? null : cell;
    }

    internal static (int Row, int Column) ParseReference(string reference)
    {
        var column = 0;
        var index = 0;
        while (index < reference.Length && char.IsLetter(reference[index]))
        {
            column = column * 26 + (char.ToUpperInvariant(reference[index]) - 'A' + 1);
            index++;
        }

        var row = int.TryParse(reference[index..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r - 1 : -1;
        return (row, column - 1);
    }
}
