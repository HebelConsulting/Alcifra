namespace Alcifra.LoadTest;

/// <summary>
/// How the simulated users are spread across client kinds — the owner's picture of a real population: about a quarter
/// on the web client, a quarter on the desktop app, a quarter on the phone and a quarter through WebDAV as a mounted
/// drive (owner, 2026-12-31; ADR 1289).
/// </summary>
/// <remarks>
/// Kinds are fixed and ordered here (browser, desktop, mobile, webdav) so the report's kind order and the chart's
/// series order never depend on a dictionary's enumeration. A kind with no users is simply absent.
/// </remarks>
public static class Mix
{
    public static readonly string[] Kinds = ["browser", "desktop", "mobile", "webdav"];

    /// <summary>Quarters, the earliest kinds taking the remainder (40 → 10/10/10/10; 30 → 8/8/7/7).</summary>
    public static IReadOnlyDictionary<string, int> Default(int users)
    {
        var quarter = users / Kinds.Length;
        var remainder = users % Kinds.Length;
        return Kinds.Select((kind, index) => (kind, count: quarter + (index < remainder ? 1 : 0)))
            .ToDictionary(pair => pair.kind, pair => pair.count);
    }

    /// <summary>Parses <c>--mix b,d,m,w</c> as COUNTS (they must add up to the user count) — counts, not weights, so
    /// the run's population is exactly what a reader of the report assumes it to be.</summary>
    public static IReadOnlyDictionary<string, int> Parse(string spec, int users)
    {
        var parts = spec.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != Kinds.Length || parts.Any(p => !int.TryParse(p, out var n) || n < 0))
        {
            throw new ArgumentException(
                $"--mix '{spec}' is not four non-negative counts: browser,desktop,mobile,webdav (e.g. 10,10,10,10).");
        }

        var values = parts.Select(int.Parse).ToArray();
        if (values.Sum() != users)
        {
            throw new ArgumentException($"--mix {spec} names {values.Sum()} users but --users says {users}; they must agree.");
        }

        return Kinds.Zip(values).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    /// <summary>"one quarter browser / one quarter desktop / one quarter mobile / one quarter WebDAV" is not
    /// arithmetic; state the counts.</summary>
    public static string Describe(IReadOnlyDictionary<string, int> mix) =>
        string.Join(" / ", Kinds.Where(kind => mix.GetValueOrDefault(kind) > 0).Select(kind => $"{mix[kind]} {kind}"));

    /// <summary>The fixed order a kind is reported and drawn in.</summary>
    public static int Order(string kind) => Array.IndexOf(Kinds, kind) is var index and >= 0 ? index : Kinds.Length;
}
