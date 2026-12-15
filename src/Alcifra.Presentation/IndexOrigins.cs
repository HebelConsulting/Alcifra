namespace Alcifra.Presentation;

/// <summary>
/// The per-value provenance vocabulary the server serves on index data (<c>origins</c>, ADR 1169) and the
/// summary the field's label carries — the rules both clients must answer identically (ADR 0650/0651),
/// which is why they live here rather than in either UI.
/// </summary>
/// <remarks>
/// Three states, one word each: <see cref="Extracted"/> (a core extractor read the value from the document's
/// own content), <see cref="Edited"/> (a person wrote it), and null (nothing can say — an import, a module,
/// a seed, or a value written before this feature). Null draws no badge, so the two known states are the only
/// ones a person sees.
/// </remarks>
public static class IndexOrigins
{
    /// <summary>A core extractor read this value from the document's content.</summary>
    public const string Extracted = "extracted";

    /// <summary>A person wrote this value by hand.</summary>
    public const string Edited = "edited";

    /// <summary>
    /// The field-level badge for an editor's LABEL: "edited" wins, because the overwrite warning is the one a
    /// person must see; else "extracted"; else none. A field whose values disagree still deserves one honest
    /// warning — a new version of the document will overwrite what was typed here.
    /// </summary>
    public static string? Summary(IEnumerable<string?> origins)
    {
        var states = origins.ToList();
        return states.Contains(Edited) ? Edited : states.Contains(Extracted) ? Extracted : null;
    }

    /// <summary>The extractor's reading beside value <paramref name="index"/> (ADR 1183), index-aligned with
    /// the values; null when there is none (an extracted value, an unknown origin, or a row that predates the
    /// column).</summary>
    public static string? MachineValueAt(IReadOnlyList<string?> machineValues, int index) =>
        index >= 0 && index < machineValues.Count && machineValues[index] is { Length: > 0 } reading ? reading : null;

    /// <summary>The one extractor reading a field's editor label names (ADR 1183): a single-value field carries
    /// at most one; when several values hold different readings there is no single value to name, so none is
    /// shown rather than a guess.</summary>
    public static string? FieldMachineValue(IEnumerable<string?> machineValues)
    {
        var readings = machineValues
            .Where(v => !string.IsNullOrEmpty(v))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return readings.Count == 1 ? readings[0] : null;
    }
}
