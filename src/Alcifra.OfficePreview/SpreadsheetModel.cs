namespace Alcifra.OfficePreview;

internal sealed class SheetModel
{
    public string Name { get; set; } = "Sheet";
    public List<SheetRow> Rows { get; } = [];
    public Dictionary<int, double> ColumnWidths { get; } = [];
    public int ColumnCount { get; set; }

    public SheetRow RowAt(int index)
    {
        while (Rows.Count <= index)
        {
            Rows.Add(new SheetRow());
        }

        return Rows[index];
    }
}

internal sealed class SheetRow
{
    public double? Height { get; set; }
    public Dictionary<int, SheetCell> Cells { get; } = [];
}

internal sealed class SheetCell
{
    public string Text { get; set; } = string.Empty;
    public bool IsNumber { get; set; }
    public QuickLookTextStyle? Style { get; set; }
    public string? Fill { get; set; }
    public QuickLookAlignment? Alignment { get; set; }
    public int ColSpan { get; set; } = 1;
    public int RowSpan { get; set; } = 1;
    public bool Covered { get; set; }
}

/// <summary>Number/date formatting shared by the xlsx and ODS readers: the common spreadsheet number-format patterns only.</summary>
internal static class SpreadsheetFormat
{
    private static readonly string[] BuiltInFormats =
    [
        "General", "0", "0.00", "#,##0", "#,##0.00", "$#,##0", "$#,##0.00", "$#,##0.00", "$#,##0.00",
        "0%", "0.00%", "0.00E+00", "# ?/?", "# ??/??", "mm-dd-yy", "d-mmm-yy", "d-mmm", "mmm-yy",
        "h:mm AM/PM", "h:mm:ss AM/PM", "h:mm", "h:mm:ss", "m/d/yy h:mm",
    ];

    public static string? BuiltIn(int id) => id >= 0 && id < BuiltInFormats.Length ? BuiltInFormats[id] : null;

    public static bool IsDateFormat(string? formatCode, int numFmtId)
    {
        if (numFmtId is >= 14 and <= 22 or 45 or 46 or 47)
        {
            return true;
        }

        if (string.IsNullOrEmpty(formatCode))
        {
            return false;
        }

        var code = StripQuoted(formatCode).ToLowerInvariant();
        return code.Contains("yy", StringComparison.Ordinal) || code.Contains("dd", StringComparison.Ordinal)
            || code.Contains("mmm", StringComparison.Ordinal) || code.Contains("h:mm", StringComparison.Ordinal)
            || code.Contains("mm:ss", StringComparison.Ordinal);
    }

    public static bool HasTime(string? formatCode, int numFmtId)
    {
        if (numFmtId is >= 18 and <= 22 or 45 or 46 or 47)
        {
            return true;
        }

        if (string.IsNullOrEmpty(formatCode))
        {
            return false;
        }

        var code = StripQuoted(formatCode).ToLowerInvariant();
        return code.Contains('h') && (code.Contains(":mm") || code.Contains("h:m"));
    }

    public static string FormatNumber(double value, string? formatCode)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(formatCode) || formatCode.Equals("General", StringComparison.OrdinalIgnoreCase))
        {
            return value.ToString("G10", System.Globalization.CultureInfo.InvariantCulture);
        }

        var code = formatCode;
        var section = StripQuoted(code).Split(';')[0];
        var percent = section.Contains('%', StringComparison.Ordinal);
        var number = percent ? value * 100 : value;
        var decimals = DecimalPlaces(section);
        var thousands = section.Contains("#,##", StringComparison.Ordinal) || section.Contains(",#", StringComparison.Ordinal);
        var pattern = (thousands ? "N" : "F") + decimals.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var text = number.ToString(pattern, System.Globalization.CultureInfo.InvariantCulture);
        if (percent)
        {
            text += "%";
        }

        var currency = CurrencySymbol(code);
        if (currency is not null)
        {
            text = CurrencyIsPrefix(code) ? currency + text : text + " " + currency;
        }

        return text;
    }

    public static string FormatDate(double serial, bool date1904, bool withTime)
    {
        var epoch = date1904 ? new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Unspecified) : new DateTime(1899, 12, 30, 0, 0, 0, DateTimeKind.Unspecified);
        if (serial < 0 || serial > 2958465)
        {
            return serial.ToString("G10", System.Globalization.CultureInfo.InvariantCulture);
        }

        var date = epoch.AddDays(serial);
        return withTime
            ? date.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string FormatIsoDate(string value, bool withTime)
    {
        if (DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
        {
            return withTime && date.TimeOfDay != TimeSpan.Zero
                ? date.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }

        return value;
    }

    public static string FormatOdsTime(string? duration)
    {
        // ISO 8601 duration "PT12H30M00S".
        if (string.IsNullOrEmpty(duration) || !duration.StartsWith("PT", StringComparison.Ordinal))
        {
            return duration ?? string.Empty;
        }

        var body = duration[2..];
        var hours = 0;
        var minutes = 0;
        var seconds = 0;
        var token = string.Empty;
        foreach (var ch in body)
        {
            if (char.IsDigit(ch))
            {
                token += ch;
            }
            else
            {
                if (int.TryParse(token, out var number))
                {
                    switch (ch)
                    {
                        case 'H': hours = number; break;
                        case 'M': minutes = number; break;
                        case 'S': seconds = number; break;
                    }
                }

                token = string.Empty;
            }
        }

        return $"{hours:00}:{minutes:00}:{seconds:00}";
    }

    private static int DecimalPlaces(string section)
    {
        var dot = section.IndexOf('.');
        if (dot < 0)
        {
            return 0;
        }

        var count = 0;
        for (var i = dot + 1; i < section.Length && (section[i] == '0' || section[i] == '#'); i++)
        {
            count++;
        }

        return Math.Min(count, 8);
    }

    private static bool CurrencyIsPrefix(string code)
    {
        var index = code.IndexOfAny(['0', '#', '?']);
        var symbol = FirstCurrencyIndex(code);
        return symbol >= 0 && (index < 0 || symbol < index);
    }

    private static int FirstCurrencyIndex(string code)
    {
        foreach (var symbol in new[] { "€", "$", "£", "¥" })
        {
            var index = code.IndexOf(symbol, StringComparison.Ordinal);
            if (index >= 0)
            {
                return index;
            }
        }

        return -1;
    }

    private static string? CurrencySymbol(string code)
    {
        foreach (var symbol in new[] { "€", "$", "£", "¥" })
        {
            if (code.Contains(symbol, StringComparison.Ordinal))
            {
                return symbol;
            }
        }

        return null;
    }

    private static string StripQuoted(string code)
    {
        var result = new System.Text.StringBuilder(code.Length);
        var inQuote = false;
        foreach (var ch in code)
        {
            if (ch == '"')
            {
                inQuote = !inQuote;
                continue;
            }

            if (inQuote || ch == '[' || ch == ']')
            {
                continue;
            }

            result.Append(ch);
        }

        return result.ToString();
    }
}
