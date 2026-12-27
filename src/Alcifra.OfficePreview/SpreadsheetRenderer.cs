using System.Globalization;

namespace Alcifra.OfficePreview;

/// <summary>
/// Turns sheet models into paginated read-only grids (ADR 1269 §3): A4 landscape pages per column band, a header of
/// column letters and a row-number gutter, cached values formatted with the common number/date patterns, cell fills
/// and text styles, merged cells, and the grid's borders as rectangles. Shared by the xlsx, ODS and CSV readers.
/// </summary>
internal static class SpreadsheetRenderer
{
    public const double PageWidth = 841.89;
    public const double PageHeight = 595.28;
    private const double Margin = 28;
    private const double RowNumberWidth = 24;
    private const double HeaderHeight = 16;
    private const double DefaultColumnWidth = 64;
    private const double DefaultRowHeight = 15;
    private const double CellPadding = 2.5;
    private const string GridStroke = "#C9C9C9";
    private const string HeaderFill = "#F2F2F2";
    private static readonly QuickLookTextStyle DefaultStyle = new(null, 10);
    private static readonly QuickLookTextStyle HeaderStyle = new(null, 8, Bold: true, Color: "#555555");

    public static QuickLookDocument Render(IReadOnlyList<SheetModel> sheets, QuickLookOptions options, ITextMeasurer measurer, string? title = null)
    {
        var pages = new List<QuickLookPage>();
        var truncated = false;
        var contentWidth = PageWidth - 2 * Margin - RowNumberWidth;
        foreach (var sheet in sheets)
        {
            if (truncated)
            {
                break;
            }

            if (sheet.Rows.Count == 0)
            {
                continue;
            }

            var columnCount = Math.Min(Math.Max(sheet.ColumnCount, 1), options.MaxSheetColumns);
            var widths = new double[columnCount];
            for (var c = 0; c < columnCount; c++)
            {
                widths[c] = sheet.ColumnWidths.TryGetValue(c, out var w) && w > 0 ? Math.Min(w, contentWidth) : DefaultColumnWidth;
            }

            for (var start = 0; start < columnCount && !truncated;)
            {
                var bandWidths = new List<double>();
                var used = 0.0;
                var end = start;
                while (end < columnCount && (end == start || used + widths[end] <= contentWidth))
                {
                    bandWidths.Add(widths[end]);
                    used += widths[end];
                    end++;
                }

                RenderBand(sheet, start, bandWidths.ToArray(), pages, options, measurer, ref truncated);
                start = end;
            }
        }

        if (pages.Count == 0)
        {
            pages.Add(new QuickLookPage(PageWidth, PageHeight, []));
        }

        return new QuickLookDocument(pages, truncated, title);
    }

    private static void RenderBand(SheetModel sheet, int bandStart, double[] bandWidths, List<QuickLookPage> pages,
        QuickLookOptions options, ITextMeasurer measurer, ref bool truncated)
    {
        var bandColumns = bandWidths.Length;
        var cellLayouts = new Dictionary<(int Row, int Column), List<QuickLookTextLine>>();
        var rowHeights = new double[sheet.Rows.Count];
        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            var row = sheet.Rows[r];
            var height = row.Height is { } declared && declared > 0 ? Math.Min(declared, 400) : DefaultRowHeight;
            foreach (var (c, cell) in row.Cells)
            {
                if (cell.Covered || c < bandStart || c >= bandStart + bandColumns)
                {
                    continue;
                }

                var span = Math.Min(Math.Max(cell.ColSpan, 1), bandStart + bandColumns - c);
                var width = Sum(bandWidths, c - bandStart, span);
                var style = cell.Style ?? DefaultStyle;
                var align = cell.Alignment ?? (cell.IsNumber ? QuickLookAlignment.Right : QuickLookAlignment.Left);
                var layout = QuickLookText.Layout([(cell.Text, style)], CellPadding, Math.Max(1, width - 2 * CellPadding), CellPadding, align, measurer, style.FontSize);
                cellLayouts[(r, c)] = layout.Lines.ToList();
                height = Math.Max(height, Math.Min(400, layout.Height + 2 * CellPadding));
            }

            rowHeights[r] = height;
        }

        var rowIndex = 0;
        while (rowIndex < sheet.Rows.Count && !truncated)
        {
            if (pages.Count >= options.MaxPages)
            {
                truncated = true;
                break;
            }

            var elements = new List<QuickLookElement>();
            var y = Margin;
            AddColumnHeader(elements, bandStart, bandWidths, y, measurer);
            y += HeaderHeight;

            while (rowIndex < sheet.Rows.Count)
            {
                var rowHeight = rowHeights[rowIndex];
                if (y + rowHeight > PageHeight - Margin + 0.01 && y > Margin + HeaderHeight)
                {
                    break;
                }

                var row = sheet.Rows[rowIndex];
                elements.Add(new QuickLookRectangle(Margin, y, RowNumberWidth, rowHeight, Fill: HeaderFill, Stroke: GridStroke, StrokeWidth: 0.5));
                var numberLayout = QuickLookText.Layout([((rowIndex + 1).ToString(CultureInfo.InvariantCulture), HeaderStyle)],
                    CellPadding, RowNumberWidth - 2 * CellPadding, CellPadding, QuickLookAlignment.Right, measurer, 8);
                foreach (var line in numberLayout.Lines)
                {
                    elements.Add(line with { X = Margin + line.X, Y = y + line.Y });
                }

                var columnIndex = 0;
                while (columnIndex < bandColumns)
                {
                    var column = bandStart + columnIndex;
                    if (row.Cells.TryGetValue(column, out var covered) && covered.Covered)
                    {
                        columnIndex++;
                        continue;
                    }

                    row.Cells.TryGetValue(column, out var cell);
                    var span = cell is null ? 1 : Math.Min(Math.Max(cell.ColSpan, 1), bandColumns - columnIndex);
                    var width = Sum(bandWidths, columnIndex, span);
                    var x = Margin + RowNumberWidth + Sum(bandWidths, 0, columnIndex);
                    var rowSpan = cell is null ? 1 : Math.Min(Math.Max(cell.RowSpan, 1), sheet.Rows.Count - rowIndex);
                    var cellHeight = 0.0;
                    for (var i = 0; i < rowSpan; i++)
                    {
                        cellHeight += rowHeights[rowIndex + i];
                    }

                    cellHeight = Math.Min(cellHeight, PageHeight - Margin - y);
                    elements.Add(new QuickLookRectangle(x, y, width, cellHeight, Fill: cell?.Fill, Stroke: GridStroke, StrokeWidth: 0.5));
                    if (cell is not null && cellLayouts.TryGetValue((rowIndex, column), out var lines))
                    {
                        foreach (var line in lines)
                        {
                            elements.Add(line with { X = x + line.X, Y = y + line.Y });
                        }
                    }

                    columnIndex += span;
                }

                y += rowHeight;
                rowIndex++;
            }

            pages.Add(new QuickLookPage(PageWidth, PageHeight, elements));
            if (pages.Count >= options.MaxPages && rowIndex < sheet.Rows.Count)
            {
                truncated = true;
            }
        }
    }

    private static void AddColumnHeader(List<QuickLookElement> elements, int bandStart, double[] bandWidths, double y, ITextMeasurer measurer)
    {
        elements.Add(new QuickLookRectangle(Margin, y, RowNumberWidth, HeaderHeight, Fill: HeaderFill, Stroke: GridStroke, StrokeWidth: 0.5));
        var x = Margin + RowNumberWidth;
        for (var i = 0; i < bandWidths.Length; i++)
        {
            var width = bandWidths[i];
            elements.Add(new QuickLookRectangle(x, y, width, HeaderHeight, Fill: HeaderFill, Stroke: GridStroke, StrokeWidth: 0.5));
            var name = ColumnName(bandStart + i);
            var layout = QuickLookText.Layout([(name, HeaderStyle)], CellPadding, Math.Max(1, width - 2 * CellPadding), CellPadding, QuickLookAlignment.Center, measurer, 8);
            foreach (var line in layout.Lines)
            {
                elements.Add(line with { X = x + line.X, Y = y + line.Y });
            }

            x += width;
        }
    }

    private static double Sum(double[] values, int start, int count)
    {
        double total = 0;
        for (var i = start; i < start + count && i < values.Length; i++)
        {
            total += values[i];
        }

        return total;
    }

    public static string ColumnName(int index)
    {
        var name = string.Empty;
        var value = index;
        while (true)
        {
            name = (char)('A' + value % 26) + name;
            value = value / 26 - 1;
            if (value < 0)
            {
                break;
            }
        }

        return name;
    }
}
