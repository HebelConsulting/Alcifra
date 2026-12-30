using System.Globalization;

namespace Alcifra.Presentation;

/// <summary>
/// How an index field's stored value reads in a detail pane, formatted identically by every client.
/// </summary>
/// <remarks>
/// A DateTime is a wire instant shown as local wall clock (<see cref="IndexInstant.Display"/>). A Number field
/// named <c>Size</c> is a byte count — the package feed's masks (App version, Edition download, Package version,
/// Linux package file, Edition blob, Edition image manifest) carry one — and reads through
/// <see cref="HumanFileSize.Format"/> rather than as an unreadable run of digits.
/// </remarks>
public static class IndexFieldDisplay
{
    /// <summary>Whether a field's values are byte counts shown through the file-size ladder.</summary>
    public static bool IsByteSize(string fieldName, string dataType) =>
        dataType == "Number" && string.Equals(fieldName, "Size", StringComparison.OrdinalIgnoreCase);

    /// <summary>The value as the detail pane SHOWS it — type-aware, never changing what is stored.</summary>
    public static string Format(string fieldName, string dataType, string value, TimeZoneInfo zone) =>
        dataType switch
        {
            "DateTime" => IndexInstant.Display(value, zone),
            _ when IsByteSize(fieldName, dataType)
                && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
                && bytes >= 0 => HumanFileSize.Format(bytes),
            _ => value,
        };
}
