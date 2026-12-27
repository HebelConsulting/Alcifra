namespace Alcifra.Presentation;

/// <summary>
/// The wire names of <see cref="OfficePreviewSource"/> (ADR 1269 §1, ADR 1270 §3). A preview row in an offline
/// cache records <c>source</c> with these names; a row written before the field existed reads as
/// <see cref="OfficePreviewSource.Server"/>.
/// </summary>
public static class OfficePreviewSources
{
    public const string ServerWire = "server";
    public const string InstalledSuiteWire = "installedSuite";
    public const string QuickLookWire = "quickLook";

    /// <summary>The wire name of <paramref name="source"/>; unknown or None reads as server.</summary>
    public static string ToWire(OfficePreviewSource source) => source switch
    {
        OfficePreviewSource.InstalledSuite => InstalledSuiteWire,
        OfficePreviewSource.QuickLook => QuickLookWire,
        _ => ServerWire,
    };

    /// <summary>The source a wire name names, or null when absent or not one of the known sources.</summary>
    public static OfficePreviewSource? TryParse(string? wire)
    {
        var value = wire?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (string.Equals(value, ServerWire, StringComparison.OrdinalIgnoreCase))
        {
            return OfficePreviewSource.Server;
        }

        if (string.Equals(value, InstalledSuiteWire, StringComparison.OrdinalIgnoreCase)
            || value.Equals("installed-suite", StringComparison.OrdinalIgnoreCase)
            || value.Equals("suite", StringComparison.OrdinalIgnoreCase))
        {
            return OfficePreviewSource.InstalledSuite;
        }

        return string.Equals(value, QuickLookWire, StringComparison.OrdinalIgnoreCase)
            || value.Equals("quick-look", StringComparison.OrdinalIgnoreCase)
            || value.Equals("quicklook", StringComparison.OrdinalIgnoreCase)
            ? OfficePreviewSource.QuickLook
            : null;
    }

    /// <summary>
    /// The source a stored row names: an absent field is the server sidecar (rows written before the source
    /// existed, ADR 1270 §3); an unrecognised value also reads as server.
    /// </summary>
    public static OfficePreviewSource ParseOrServer(string? wire) => TryParse(wire) ?? OfficePreviewSource.Server;
}
