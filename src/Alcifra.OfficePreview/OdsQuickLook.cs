using System.Globalization;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

/// <summary>Reads .ods (OpenDocument spreadsheet) into sheet models: cached values by value type, cell styles and
/// fills, column widths, row heights, repeated rows/columns/cells (bounded) and spanned cells.</summary>
internal static class OdsQuickLook
{
    public static QuickLookDocument? Parse(byte[] bytes, ITextMeasurer measurer, QuickLookOptions options)
    {
        using var package = QuickLookPackage.Open(bytes, options);
        if (package is null)
        {
            return null;
        }

        var content = package.ReadXml("content.xml");
        var spreadsheet = content?.Root?.All("spreadsheet").FirstOrDefault();
        if (spreadsheet is null)
        {
            return null;
        }

        var styles = OdfStyleSet.Load(package);
        var cellBudget = 0;
        var truncated = false;
        var models = new List<SheetModel>();
        foreach (var table in spreadsheet.Children("table"))
        {
            if (models.Count >= options.MaxPages)
            {
                truncated = true;
                break;
            }

            var model = ReadTable(table, styles, options, ref cellBudget, ref truncated);
            if (model.Rows.Count > 0)
            {
                models.Add(model);
            }
        }

        if (models.Count == 0)
        {
            return null;
        }

        var document = SpreadsheetRenderer.Render(models, options, measurer);
        return truncated ? new QuickLookDocument(document.Pages, true, document.Title) : document;
    }

    private static SheetModel ReadTable(XElement table, OdfStyleSet styles, QuickLookOptions options, ref int cellBudget, ref bool truncated)
    {
        var model = new SheetModel { Name = table.AttributeValue("name") ?? "Sheet" };
        var columnDefaultStyles = new List<string?>();
        var columnWidths = new List<double?>();
        foreach (var column in table.All("table-column"))
        {
            var repeat = ParseInt(column.AttributeValue("number-columns-repeated"), 1);
            var styleName = column.AttributeValue("style-name");
            var defaultStyle = column.AttributeValue("default-cell-style-name");
            var width = styles.Resolve(styleName).ColumnWidth;
            for (var i = 0; i < repeat && columnWidths.Count < options.MaxSheetColumns; i++)
            {
                columnWidths.Add(width);
                columnDefaultStyles.Add(defaultStyle);
            }

            if (columnWidths.Count >= options.MaxSheetColumns)
            {
                break;
            }
        }

        for (var c = 0; c < columnWidths.Count; c++)
        {
            if (columnWidths[c] is { } width)
            {
                model.ColumnWidths[c] = Math.Clamp(width, 8, 400);
            }
        }

        var logicalRow = 0;
        foreach (var rowElement in table.Children("table-row"))
        {
            if (model.Rows.Count >= options.MaxSheetRows || cellBudget >= options.MaxCells)
            {
                truncated = true;
                break;
            }

            var repeat = Math.Clamp(ParseInt(rowElement.AttributeValue("number-rows-repeated"), 1), 1, options.MaxSheetRows);
            var rowStyle = styles.Resolve(rowElement.AttributeValue("style-name"));
            var rowDefault = rowElement.AttributeValue("default-cell-style-name");
            var cells = ReadRow(rowElement, styles, columnDefaultStyles, rowDefault, options, ref cellBudget, ref truncated, out var columnCount, out var merges);
            if (columnCount > model.ColumnCount)
            {
                model.ColumnCount = Math.Min(columnCount, options.MaxSheetColumns);
            }

            if (cells.Count == 0 && merges.Count == 0)
            {
                logicalRow += repeat;
                continue;
            }

            var times = Math.Min(repeat, options.MaxSheetRows - logicalRow);
            for (var copy = 0; copy < times && logicalRow < options.MaxSheetRows; copy++)
            {
                var sheetRow = model.RowAt(logicalRow);
                sheetRow.Height = rowStyle.RowHeight;
                foreach (var (column, cell) in cells)
                {
                    sheetRow.Cells[column] = Clone(cell);
                }

                foreach (var (column, colSpan, rowSpan, anchorRowOffset) in merges)
                {
                    ApplySpan(model, logicalRow + anchorRowOffset, column, colSpan, rowSpan, options);
                }

                logicalRow++;
            }

            if (logicalRow >= options.MaxSheetRows)
            {
                truncated = true;
                break;
            }
        }

        return model;
    }

    private static Dictionary<int, SheetCell> ReadRow(XElement rowElement, OdfStyleSet styles, IReadOnlyList<string?> columnDefaultStyles,
        string? rowDefaultStyle, QuickLookOptions options, ref int cellBudget, ref bool truncated,
        out int columnCount, out List<(int Column, int ColSpan, int RowSpan, int RowOffset)> merges)
    {
        var cells = new Dictionary<int, SheetCell>();
        merges = [];
        var column = 0;
        columnCount = 0;
        var rowDefaultResolved = styles.Resolve(rowDefaultStyle);
        foreach (var element in rowElement.Elements())
        {
            var local = element.Name.LocalName;
            if (local == "covered-table-cell")
            {
                var repeat = Math.Clamp(ParseInt(element.AttributeValue("number-columns-repeated"), 1), 1, options.MaxSheetColumns);
                for (var i = 0; i < repeat && column < options.MaxSheetColumns; i++, column++)
                {
                    cells[column] = new SheetCell { Covered = true };
                }

                continue;
            }

            if (local != "table-cell")
            {
                continue;
            }

            var repeats = ParseInt(element.AttributeValue("number-columns-repeated"), 1);
            var colSpan = Math.Max(1, ParseInt(element.AttributeValue("number-columns-spanned"), 1));
            var rowSpan = Math.Max(1, ParseInt(element.AttributeValue("number-rows-spanned"), 1));
            var styleName = element.AttributeValue("style-name")
                ?? (column < columnDefaultStyles.Count ? columnDefaultStyles[column] : null) ?? rowDefaultStyle;
            var resolved = styleName is null ? rowDefaultResolved : styles.Resolve(styleName);
            var text = CellValue(element, out var isNumber);
            var cell = new SheetCell
            {
                Text = text ?? string.Empty,
                IsNumber = isNumber,
                Style = new QuickLookTextStyle(null, resolved.FontSize ?? 10, resolved.Bold, resolved.Italic, resolved.Underline, resolved.Strike,
                    resolved.Color ?? "#111111", resolved.TextBackground),
                Fill = resolved.Fill,
                Alignment = resolved.Alignment,
                ColSpan = Math.Min(colSpan, options.MaxSheetColumns - column),
                RowSpan = Math.Min(rowSpan, options.MaxSheetRows),
            };

            var hasContent = text is { Length: > 0 } || colSpan > 1 || rowSpan > 1;
            // Repeated empty cells (ODF pads with thousands) are advanced past without materialising them.
            if (!hasContent)
            {
                column = Math.Min(options.MaxSheetColumns, column + Math.Max(1, Math.Min(repeats, options.MaxSheetColumns - column)));
                continue;
            }

            var copies = Math.Min(Math.Max(1, repeats), options.MaxSheetColumns - column);
            for (var i = 0; i < copies && column < options.MaxSheetColumns; i++, column++)
            {
                if (cellBudget >= options.MaxCells)
                {
                    truncated = true;
                    break;
                }

                cells[column] = i == 0 ? cell : Clone(cell);
                if (i == 0 && (colSpan > 1 || rowSpan > 1))
                {
                    merges.Add((column, cell.ColSpan, cell.RowSpan, 0));
                }

                cellBudget++;
                columnCount = Math.Max(columnCount, column + (i == 0 ? cell.ColSpan : 1));
            }
        }

        // Spanned cells cover positions after the anchor in the same row.
        foreach (var (anchor, colSpan, rowSpan, _) in merges)
        {
            for (var c = anchor + 1; c < anchor + colSpan && c < options.MaxSheetColumns; c++)
            {
                cells[c] = new SheetCell { Covered = true };
            }

            columnCount = Math.Max(columnCount, anchor + colSpan);
        }

        return cells;
    }

    private static void ApplySpan(SheetModel model, int row, int column, int colSpan, int rowSpan, QuickLookOptions options)
    {
        var anchor = model.RowAt(row);
        if (anchor.Cells.TryGetValue(column, out var cell))
        {
            cell.ColSpan = Math.Max(cell.ColSpan, Math.Min(colSpan, options.MaxSheetColumns - column));
            cell.RowSpan = Math.Max(cell.RowSpan, Math.Min(rowSpan, options.MaxSheetRows - row));
        }

        for (var r = row; r < row + rowSpan && r < options.MaxSheetRows; r++)
        {
            var target = model.RowAt(r);
            for (var c = column; c < column + colSpan && c < options.MaxSheetColumns; c++)
            {
                if (r == row && c == column)
                {
                    continue;
                }

                if (target.Cells.TryGetValue(c, out var existing) && !existing.Covered)
                {
                    // A covered cell written by the generator still carries no value to draw.
                    target.Cells[c] = new SheetCell { Covered = true };
                }
                else if (!target.Cells.ContainsKey(c))
                {
                    target.Cells[c] = new SheetCell { Covered = true };
                }
            }
        }
    }

    private static SheetCell Clone(SheetCell cell) => new()
    {
        Text = cell.Text,
        IsNumber = cell.IsNumber,
        Style = cell.Style,
        Fill = cell.Fill,
        Alignment = cell.Alignment,
        ColSpan = cell.ColSpan,
        RowSpan = cell.RowSpan,
        Covered = cell.Covered,
    };

    private static string? CellValue(XElement cell, out bool isNumber)
    {
        isNumber = false;
        var type = cell.AttributeValue("value-type");
        switch (type)
        {
            case "float":
            case "currency":
                if (double.TryParse(cell.AttributeValue("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    isNumber = true;
                    return SpreadsheetFormat.FormatNumber(number, null);
                }

                return cell.AttributeValue("value");
            case "percentage":
                if (double.TryParse(cell.AttributeValue("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
                {
                    isNumber = true;
                    return SpreadsheetFormat.FormatNumber(percent * 100, "0.00") + "%";
                }

                return cell.AttributeValue("value");
            case "date":
                var date = cell.AttributeValue("date-value") ?? string.Empty;
                return SpreadsheetFormat.FormatIsoDate(date, withTime: date.Contains('T'));
            case "time":
                return SpreadsheetFormat.FormatOdsTime(cell.AttributeValue("time-value"));
            case "boolean":
                return cell.AttributeValue("boolean-value") is "true" or "1" ? "TRUE" : "FALSE";
            case "string":
                return CellText(cell) ?? cell.AttributeValue("string-value") ?? string.Empty;
            default:
                var content = CellText(cell);
                return string.IsNullOrEmpty(content) ? null : content;
        }
    }

    private static string? CellText(XElement cell)
    {
        var paragraphs = cell.Children("p").Select(p => p.Value.Trim()).Where(text => text.Length > 0).ToList();
        return paragraphs.Count == 0 ? null : string.Join("\n", paragraphs);
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
}
