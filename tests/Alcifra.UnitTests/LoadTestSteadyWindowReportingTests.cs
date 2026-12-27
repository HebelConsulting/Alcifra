using Alcifra.LoadTest;

namespace Alcifra.UnitTests;

// The nightly analysis (#3003, 2026-12-27) had to read the warm-up/steady split out of the measure job's
// console log to compute steady-window-only and calm/burst numbers. The record now carries the window itself,
// so the analysis reads it from summary.json like every other figure in the verdict.
public class LoadTestSteadyWindowReportingTests
{
    [Fact]
    public void The_json_records_the_steady_window_bounds()
    {
        var from = new DateTimeOffset(2026, 12, 27, 4, 40, 12, TimeSpan.Zero);
        var json = Report.Json(Result(from, from.AddMinutes(15)));

        Assert.Contains("\"steadyFrom\": \"2026-12-27T04:40:12+00:00\"", json, StringComparison.Ordinal);
        Assert.Contains("\"steadyUntil\": \"2026-12-27T04:55:12+00:00\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_record_without_the_window_still_serializes()
    {
        // Records written before the field existed must stay readable by the analysis tools.
        var json = Report.Json(Result(steadyFrom: null, steadyUntil: null));

        Assert.Contains("\"steadyFrom\": null", json, StringComparison.Ordinal);
    }

    private static ScenarioResult Result(DateTimeOffset? steadyFrom, DateTimeOffset? steadyUntil) => new(
        "steady10",
        "http://target",
        Users: 10,
        new Dictionary<string, int> { ["browser"] = 10 },
        DateTimeOffset.UtcNow,
        TimeSpan.FromMinutes(16),
        new Dictionary<string, KindResult>
        {
            ["browser"] = new(
                Users: 10,
                new Dictionary<string, TimeSpan> { ["search"] = TimeSpan.FromMilliseconds(400) },
                new Dictionary<string, TimeSpan> { ["search"] = TimeSpan.FromMilliseconds(420) },
                new Dictionary<string, int>()),
        },
        Pacing.Realistic,
        0,
        new Dictionary<string, int>(),
        0,
        0,
        [],
        GeneratorPeakCpu: 10,
        GeneratorValid: true,
        SteadyFrom: steadyFrom,
        SteadyUntil: steadyUntil);
}
