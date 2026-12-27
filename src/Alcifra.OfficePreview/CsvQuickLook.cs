using System.Globalization;
using System.Text;

namespace Alcifra.OfficePreview;

/// <summary>Reads CSV (comma, semicolon or tab delimited; RFC 4180 quoting) into one sheet model — the spreadsheet
/// renderer draws it like any other grid, with the first row styled as a header when there is more than one row.</summary>
internal static class CsvQuickLook
{
    public static QuickLookDocument? Parse(byte[] bytes, ITextMeasurer measurer, QuickLookOptions options)
    {
        if (bytes.Length == 0 || bytes.Length > options.MaxInputBytes)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        var delimiter = DetectDelimiter(text);
        var rows = ParseRows(text, delimiter, options, out var truncated);
        if (rows.Count == 0)
        {
            return null;
        }

        var model = new SheetModel { Name = "CSV" };
        var widths = new double[Math.Min(rows.Max(r => r.Count), options.MaxSheetColumns)];
        for (var r = 0; r < rows.Count && r < options.MaxSheetRows; r++)
        {
            var source = rows[r];
            var sheetRow = model.RowAt(r);
            var header = r == 0 && rows.Count > 1;
            for (var c = 0; c < source.Count && c < options.MaxSheetColumns; c++)
            {
                var value = source[c].Trim();
                if (value.Length == 0)
                {
                    continue;
                }

                var cell = new SheetCell
                {
                    Text = value,
                    IsNumber = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
                    Style = new QuickLookTextStyle(null, 10, Bold: header, Color: header ? "#222222" : "#111111"),
                    Fill = header ? "#EEEEEE" : null,
                };
                sheetRow.Cells[c] = cell;
                model.ColumnCount = Math.Max(model.ColumnCount, c + 1);
                var estimate = measurer.Measure(value, new QuickLookTextStyle(null, 10)) + 2 * 2.5 + 4;
                if (c < widths.Length)
                {
                    widths[c] = Math.Max(widths[c], Math.Clamp(estimate, 36, 240));
                }
            }
        }

        for (var c = 0; c < widths.Length; c++)
        {
            if (widths[c] > 0)
            {
                model.ColumnWidths[c] = widths[c];
            }
        }

        var document = SpreadsheetRenderer.Render([model], options, measurer);
        return truncated ? new QuickLookDocument(document.Pages, true, document.Title) : document;
    }

    private static char DetectDelimiter(string text)
    {
        var lineEnd = text.IndexOfAny(['\r', '\n']);
        var line = lineEnd >= 0 ? text[..lineEnd] : text;
        var best = ',';
        var bestCount = 0;
        foreach (var candidate in new[] { ',', ';', '\t' })
        {
            var count = 0;
            var inQuotes = false;
            foreach (var ch in line)
            {
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (!inQuotes && ch == candidate)
                {
                    count++;
                }
            }

            if (count > bestCount)
            {
                best = candidate;
                bestCount = count;
            }
        }

        return best;
    }

    private static List<List<string>> ParseRows(string text, char delimiter, QuickLookOptions options, out bool truncated)
    {
        truncated = false;
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var index = 0;
        void EndField()
        {
            row.Add(field.ToString());
            field.Clear();
        }

        void EndRow()
        {
            EndField();
            rows.Add(row);
            row = new List<string>();
        }

        while (index < text.Length)
        {
            var ch = text[index++];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (index < text.Length && text[index] == '"')
                    {
                        field.Append('"');
                        index++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"' && field.Length == 0)
            {
                inQuotes = true;
            }
            else if (ch == delimiter)
            {
                EndField();
            }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && index < text.Length && text[index] == '\n')
                {
                    index++;
                }

                EndRow();
                if (rows.Count >= options.MaxSheetRows)
                {
                    truncated = index < text.Length;
                    break;
                }
            }
            else
            {
                field.Append(ch);
            }

            if (row.Count > options.MaxSheetColumns * 4)
            {
                EndRow();
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            EndRow();
        }

        // Trim trailing empty rows.
        while (rows.Count > 0 && rows[^1].All(string.IsNullOrWhiteSpace))
        {
            rows.RemoveAt(rows.Count - 1);
        }

        if (rows.Any(r => r.Count > options.MaxSheetColumns))
        {
            truncated = true;
            foreach (var r in rows)
            {
                if (r.Count > options.MaxSheetColumns)
                {
                    r.RemoveRange(options.MaxSheetColumns, r.Count - options.MaxSheetColumns);
                }
            }
        }

        return rows;
    }
}
