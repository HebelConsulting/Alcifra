using System.Globalization;

namespace Alcifra.LoadTest;

/// <summary>One interval of the steady window contaminated by independent host-side evidence.</summary>
public sealed record StallWindow(DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// What the host-side samplers saw during one scenario's steady state (#3003, 2026-12-30 analysis). The
/// kiosk is an OpenVZ container on a shared host: host-wide stalls take CPU away from the whole container
/// (sampler gaps, load1 spikes, health probes in the seconds) while the guest itself is idle and steal/iowait
/// stay zero. Those windows belong to the environment, not to the product, so the verdict is judged on the
/// calm samples outside them and a contaminated run is INVALID rather than FAIL.
/// <para>
/// A stall WINDOW comes only from the runner's health probe — a slow or failed probe is proof that the tested
/// path was affected (#3134, ADR 1293). Host-wide <c>load1</c> spikes and sampler gaps are kept as ATTRIBUTION
/// evidence (they explain slow requests that also occurred) but never invalidate a clean run on their own: on
/// OpenVZ a neighbour's burst raises host-wide load while this container stays healthy.
/// </para>
/// </summary>
public sealed record HostContention(
    bool Available,
    IReadOnlyList<StallWindow> Windows,
    double PeakLoad1 = 0,
    double MaxSamplerGapSeconds = 0,
    double MaxProbeMs = 0,
    int SlowProbes = 0)
{
    /// <summary>Used when no sampler files were supplied (a local calibration run): no host judgement.</summary>
    public static readonly HostContention Unavailable = new(false, []);

    public bool Contended => Available && Windows.Count > 0;

    /// <summary>
    /// Whether host-wide signals (load1 ≥ threshold or a sampler gap ≥ threshold) were observed. Attribution
    /// evidence only: without a slow/failed health probe they do not make the run contended (#3134).
    /// </summary>
    public bool HasHostWideSignals =>
        Available
        && (PeakLoad1 >= HostContentionDetector.Load1Threshold
            || MaxSamplerGapSeconds >= HostContentionDetector.SamplerGapSeconds);

    /// <summary>Whether an action's [start, end] overlaps a host-contention window.</summary>
    public bool Overlaps(DateTimeOffset from, DateTimeOffset to) =>
        Available && Windows.Any(w => w.From <= to && w.To >= from);
}

/// <summary>
/// Reads the two independent host-side artefacts the benchmark workflow records while it measures: the kiosk
/// system sampler (samples-system.csv) and the runner's /health/live probe (health-probe.csv). Both are optional:
/// without them the run still gets a calm/steady comparison only if no evidence exists, and the caller passes
/// <see cref="HostContention.Unavailable"/>.
/// </summary>
public static class HostContentionDetector
{
    public const string SystemSamplesVariable = "ALCIFRA_BENCH_SYSTEM_SAMPLES";
    public const string HealthProbeVariable = "ALCIFRA_BENCH_HEALTH_PROBE";

    /// <summary>The kiosk's host load1 is host-wide on OpenVZ; quiet windows stay well below this.</summary>
    public const double Load1Threshold = 8.0;

    /// <summary>The sampler runs every 2 s; a gap of this length means the kiosk or its SSH session stalled.</summary>
    public const double SamplerGapSeconds = 5.0;

    /// <summary>A /health/live answer slower than this is a host/edge pause, not normal probe latency.</summary>
    public const double ProbeSlowMs = 1000.0;

    /// <summary>Padding around an evidence timestamp, so action samples overlapping the stall are excluded too.</summary>
    public static readonly TimeSpan Pad = TimeSpan.FromSeconds(30);

    public static HostContention ReadFromEnvironment(DateTimeOffset steadyFrom, DateTimeOffset steadyUntil) =>
        Read(
            Environment.GetEnvironmentVariable(SystemSamplesVariable),
            Environment.GetEnvironmentVariable(HealthProbeVariable),
            steadyFrom,
            steadyUntil);

    /// <summary>Reads both artefact paths (either may be null or missing) for one steady window.</summary>
    public static HostContention Read(
        string? systemSamplesPath,
        string? healthProbePath,
        DateTimeOffset steadyFrom,
        DateTimeOffset steadyUntil)
    {
        var windows = new List<StallWindow>();
        var available = false;
        var peakLoad = 0.0;
        var maxGap = 0.0;
        var maxProbe = 0.0;
        var slowProbes = 0;

        if (systemSamplesPath is { Length: > 0 } && File.Exists(systemSamplesPath))
        {
            available = true;
            ReadSystemSamples(systemSamplesPath, steadyFrom, steadyUntil, ref peakLoad, ref maxGap);
        }

        if (healthProbePath is { Length: > 0 } && File.Exists(healthProbePath))
        {
            available = true;
            ReadHealthProbes(healthProbePath, steadyFrom, steadyUntil, windows, ref maxProbe, ref slowProbes);
        }

        if (!available)
        {
            return HostContention.Unavailable;
        }

        return new HostContention(
            true,
            Merge(windows),
            Math.Round(peakLoad, 2),
            Math.Round(maxGap, 1),
            Math.Round(maxProbe, 0),
            slowProbes);
    }

    private static void ReadSystemSamples(
        string path,
        DateTimeOffset steadyFrom,
        DateTimeOffset steadyUntil,
        ref double peakLoad,
        ref double maxGap)
    {
        var samples = new List<(DateTimeOffset At, double Load1)>();
        foreach (var line in ReadLinesShared(path))
        {
            // The sampler's own format is timestamp,load1,... — the first two columns are unquoted and enough
            // for both evidence tests; malformed partial lines at the end of a live file are simply skipped.
            var parts = line.Split(',', 3);
            if (parts.Length < 2 || !DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                continue;
            }

            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var load))
            {
                continue;
            }

            if (at >= steadyFrom - Pad && at <= steadyUntil + Pad)
            {
                samples.Add((at, load));
            }
        }

        samples.Sort((a, b) => a.At.CompareTo(b.At));

        for (var i = 0; i < samples.Count; i++)
        {
            var (at, load) = samples[i];
            if (at >= steadyFrom && at <= steadyUntil)
            {
                peakLoad = Math.Max(peakLoad, load);
            }

            if (i == 0)
            {
                continue;
            }

            var previous = samples[i - 1].At;
            var gap = (at - previous).TotalSeconds;
            if (gap < SamplerGapSeconds || at < steadyFrom || previous > steadyUntil)
            {
                continue;
            }

            maxGap = Math.Max(maxGap, gap);
        }
    }

    private static void ReadHealthProbes(
        string path,
        DateTimeOffset steadyFrom,
        DateTimeOffset steadyUntil,
        List<StallWindow> windows,
        ref double maxProbe,
        ref int slowProbes)
    {
        foreach (var line in ReadLinesShared(path))
        {
            // timestamp,status,elapsed_ms,error — a transport failure leaves status blank and error set.
            var parts = line.Split(',', 4);
            if (parts.Length < 3 || !DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                continue;
            }

            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var elapsedMs))
            {
                continue;
            }

            var status = parts[1].Trim();
            var error = parts.Length > 3 ? parts[3].Trim() : string.Empty;
            var slow = elapsedMs >= ProbeSlowMs || (status.Length > 0 && status != "200") || error.Length > 0;
            if (!slow || at < steadyFrom - Pad || at > steadyUntil + Pad)
            {
                continue;
            }

            if (at >= steadyFrom && at <= steadyUntil)
            {
                maxProbe = Math.Max(maxProbe, elapsedMs);
                slowProbes++;
            }

            windows.Add(new StallWindow(at - Pad, at + TimeSpan.FromMilliseconds(Math.Max(elapsedMs, 0)) + Pad));
        }
    }

    private static List<StallWindow> Merge(List<StallWindow> windows)
    {
        if (windows.Count == 0)
        {
            return [];
        }

        var sorted = windows.OrderBy(w => w.From).ThenBy(w => w.To).ToList();
        var merged = new List<StallWindow> { sorted[0] };
        foreach (var next in sorted.Skip(1))
        {
            var last = merged[^1];
            if (next.From <= last.To + TimeSpan.FromSeconds(1))
            {
                merged[^1] = new StallWindow(last.From, next.To > last.To ? next.To : last.To);
            }
            else
            {
                merged.Add(next);
            }
        }

        return merged;
    }

    private static IEnumerable<string> ReadLinesShared(string path)
    {
        // The workflow's sampler may still be appending while the scenario computes its verdict — share-read so
        // a writer never blocks us and a partial final line is ignored by the parsers.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }
}
