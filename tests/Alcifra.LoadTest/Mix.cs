namespace Alcifra.LoadTest;

/// <summary>
/// How the simulated users are spread across client kinds — the owner's picture of a real population: about a third
/// on the web client, a third on the desktop app, a third on the phone (2026-12-07).
/// </summary>
/// <remarks>
/// Kinds are fixed and ordered here (browser, desktop, mobile) so the report's kind order and the chart's series
/// order never depend on a dictionary's enumeration. A kind with no users is simply absent.
/// </remarks>
public static class Mix
{
    public static readonly string[] Kinds = ["browser", "desktop", "mobile"];

    /// <summary>Thirds, the browser taking the remainder (30 → 10/10/10; 10 → 4/3/3).</summary>
    public static IReadOnlyDictionary<string, int> Default(int users)
    {
        var third = users / 3;
        return new Dictionary<string, int>
        {
            ["browser"] = users - 2 * third,
            ["desktop"] = third,
            ["mobile"] = third,
        };
    }

    /// <summary>Parses <c>--mix b,d,m</c> as COUNTS (they must add up to the user count) — counts, not weights, so the
    /// run's population is exactly what a reader of the report assumes it to be.</summary>
    public static IReadOnlyDictionary<string, int> Parse(string spec, int users)
    {
        var parts = spec.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != Kinds.Length || parts.Any(p => !int.TryParse(p, out var n) || n < 0))
        {
            throw new ArgumentException($"--mix '{spec}' is not three non-negative counts: browser,desktop,mobile (e.g. 10,10,10).");
        }

        var values = parts.Select(int.Parse).ToArray();
        if (values.Sum() != users)
        {
            throw new ArgumentException($"--mix {spec} names {values.Sum()} users but --users says {users}; they must agree.");
        }

        return Kinds.Zip(values).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    /// <summary>"one third browser / one third desktop / one third mobile" is not arithmetic; state the counts.</summary>
    public static string Describe(IReadOnlyDictionary<string, int> mix) =>
        string.Join(" / ", Kinds.Where(kind => mix.GetValueOrDefault(kind) > 0).Select(kind => $"{mix[kind]} {kind}"));

    /// <summary>The fixed order a kind is reported and drawn in.</summary>
    public static int Order(string kind) => Array.IndexOf(Kinds, kind) is var index and >= 0 ? index : Kinds.Length;
}
