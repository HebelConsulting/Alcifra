using System.Diagnostics;
using System.Globalization;

namespace Alcifra.LoadTest;

/// <summary>One attempt at one named action: how long it took, and whether it worked.</summary>
/// <param name="Action">The workload step — "login", "open preview", "search", … — as reported.</param>
/// <param name="Kind">
/// Which client the user was on — "browser", "desktop" or "mobile". The same logical action costs differently per
/// kind (a browser renders, a native client does not), so every comparison the report makes is per kind.
/// </param>
/// <param name="User">
/// Which simulated user made the attempt.
/// </param>
/// <param name="StartedAt">When it began, so a run can be sliced into warm-up and steady state.</param>
/// <param name="Duration">Wall-clock, including whatever the server took to be slow.</param>
/// <param name="Failed">
/// True only for an action that did not complete: an exception, a non-success status, an element that never
/// appeared inside the harness's generous ceiling. A SLOW action is not a failure — it is the measurement.
/// </param>
/// <param name="Error">The failure's first line, so a report can say what broke rather than how many did.</param>
/// <param name="Canceled">
/// True when the harness's own shutdown stopped the action while it was in flight (#2850), never when the target or
/// a client canceled a request on its own. A canceled action is NOT a failure: it says nothing about the target and
/// is counted and reported separately ("canceled at shutdown").
/// </param>
/// <remarks>
/// <b><paramref name="User"/> exists because the first kiosk run could not answer a first-order question.</b>
/// It produced 32 timeouts in four clusters, and "all ten users are wedged" and "one user is wedged and
/// retrying" are completely different findings — one is an outage, the other is a stuck browser. Without a
/// per-user column the data could not distinguish them, and the write-up had to say so.
/// </remarks>
public sealed record ActionSample(
    string Action, string Kind, int User, DateTimeOffset StartedAt, TimeSpan Duration, bool Failed, string? Error = null,
    bool Canceled = false, string? Phases = null, string? CorrelationId = null);

/// <summary>
/// Sub-step timings and the correlation id of one timed action (#2916 T2). Steps are recorded in order as
/// <c>name=ms;name=ms</c> — small enough for a CSV cell, no quoting, and read by the next morning's analysis.
/// </summary>
public sealed class ActionTrace
{
    private readonly List<(string Name, double Ms)> _phases = [];
    private readonly Lock _gate = new();
    private Stopwatch? _clock;
    private TimeSpan _last;

    /// <summary>The X-Correlation-ID sent with this action's API requests, so the server logs can be joined.</summary>
    public string? CorrelationId { get; set; }

    internal void Start()
    {
        _clock = Stopwatch.StartNew();
        _last = TimeSpan.Zero;
    }

    /// <summary>Ends the current phase and starts the next; called at each step boundary.</summary>
    public void Mark(string name)
    {
        if (_clock is null)
        {
            return;
        }

        var now = _clock.Elapsed;
        Record(name, now - _last);
        _last = now;
    }

    /// <summary>Records a phase the caller timed itself (e.g. a step inside ApiClient).</summary>
    public void Record(string name, TimeSpan duration)
    {
        lock (_gate)
        {
            _phases.Add((name, Math.Round(duration.TotalMilliseconds, 1)));
        }
    }

    public string? PhasesText
    {
        get
        {
            lock (_gate)
            {
                return _phases.Count == 0
                    ? null
                    : string.Join(';', _phases.Select(p => $"{p.Name}={p.Ms.ToString(CultureInfo.InvariantCulture)}"));
            }
        }
    }
}

/// <summary>
/// Times workload actions. It never fails one.
/// </summary>
/// <remarks>
/// <para>
/// <b>The whole point of this class is that it measures rather than asserts (#705).</b> A test harness turns a
/// slow action into a red test; a load harness must turn it into a data point, because "it took 9 seconds" is
/// the finding. An action that throws is recorded as failed and the loop continues — a run that stops at the
/// first error cannot answer "how long did it take to recover", which is half the question.
/// </para>
/// <para>
/// This is also why the Playwright timeouts here are set wide (see <see cref="Runner"/>): the suite's CI-tuned
/// values would convert exactly the degradation this exists to measure into a harness crash. The action-vs-
/// assertion timeout split has bitten this repository before.
/// </para>
/// </remarks>
public sealed class ActionLog
{
    private readonly List<ActionSample> _samples = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<ActionSample> Samples
    {
        get
        {
            lock (_gate)
            {
                return [.. _samples];
            }
        }
    }

    /// <summary>Runs <paramref name="action"/>, timing it, and records the outcome either way.</summary>
    /// <param name="shutdownToken">
    /// The harness's own stop token. Only when THIS token is cancelled does an
    /// <see cref="OperationCanceledException"/> count as canceled at shutdown; a cancellation the harness did not
    /// trigger (a client timeout, an HTTP 499, a request the server dropped) stays a failure (#2850).
    /// </param>
    public Task<ActionSample> TimeAsync(
        string name, string kind, int user, Func<Task> action, CancellationToken shutdownToken = default) =>
        TimeAsync(name, kind, user, _ => action(), shutdownToken);

    public async Task<ActionSample> TimeAsync(
        string name, string kind, int user, Func<ActionTrace, Task> action, CancellationToken shutdownToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var trace = new ActionTrace();
        trace.Start();
        string? error = null;
        var canceled = false;

        try
        {
            await action(trace);
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            // The harness stopped this one itself, during shutdown: not an observation about the target.
            canceled = true;
            error = "canceled at shutdown";
        }
        catch (Exception failure)
        {
            error = DescribeFailure(failure);
        }

        stopwatch.Stop();
        var sample = new ActionSample(name, kind, user, startedAt, stopwatch.Elapsed, error is not null && !canceled, error, canceled,
            trace.PhasesText, trace.CorrelationId);
        lock (_gate)
        {
            _samples.Add(sample);
        }

        return sample;
    }

    // The first line of the failure and of up to two inner exceptions. A Playwright timeout's message is a whole
    // call log, and a report wants the failure's identity, not its transcript — but an HttpClient refusal is
    // usually just "An error occurred while sending the request." while the inner exception names the socket,
    // DNS or TLS cause the analysis needs (52 warm-up failures on the 2026-12-31 cell run could not be told
    // apart from that generic outer line).
    private static string DescribeFailure(Exception failure)
    {
        var parts = new List<string>();
        for (Exception? current = failure; current is not null && parts.Count < 3; current = current.InnerException)
        {
            var line = current.Message.Split('\n')[0].Trim();
            if (line.Length > 0 && !parts.Contains(line))
            {
                parts.Add(line);
            }
        }

        return string.Join(" -> ", parts);
    }

    /// <summary>The p95 of the completed attempts at one action, or null when there are none.</summary>
    /// <remarks>
    /// FAILED attempts are excluded on purpose. A failure's duration is the timeout ceiling, not a latency, and
    /// letting it into the percentile would make an outage look like slowness — the report counts failures
    /// separately, where they carry more weight than any percentile.
    /// </remarks>
    public TimeSpan? P95(string action, DateTimeOffset? since = null, string? kind = null, Func<ActionSample, bool>? where = null) =>
        Percentile(action, 0.95, since, kind, where);

    public TimeSpan? Median(string action, DateTimeOffset? since = null, string? kind = null) => Percentile(action, 0.50, since, kind);

    private TimeSpan? Percentile(string action, double quantile, DateTimeOffset? since, string? kind, Func<ActionSample, bool>? where = null)
    {
        var durations = Samples
            .Where(s => s.Action == action && !s.Failed && !s.Canceled && (since is null || s.StartedAt >= since)
                && (kind is null || s.Kind == kind) && (where is null || where(s)))
            .Select(s => s.Duration)
            .OrderBy(d => d)
            .ToList();

        if (durations.Count == 0)
        {
            return null;
        }

        // Nearest-rank: with the handful of samples a short run produces, interpolation invents precision the
        // data does not have.
        var rank = (int)Math.Ceiling(quantile * durations.Count) - 1;
        return durations[Math.Clamp(rank, 0, durations.Count - 1)];
    }

    public IReadOnlyList<string> Actions(string? kind = null) =>
        [.. Samples.Where(s => kind is null || s.Kind == kind).Select(s => s.Action).Distinct().Order()];

    /// <summary>How many completed attempts at one action satisfy an optional filter (e.g. calm samples).</summary>
    public int Count(string action, DateTimeOffset? since = null, string? kind = null, Func<ActionSample, bool>? where = null) =>
        Samples.Count(s => s.Action == action && !s.Failed && !s.Canceled && (since is null || s.StartedAt >= since)
            && (kind is null || s.Kind == kind) && (where is null || where(s)));

    public int Failures(DateTimeOffset? since = null) =>
        Samples.Count(s => s.Failed && (since is null || s.StartedAt >= since));

    /// <summary>Failures per client kind, so the summary can say which kind met them.</summary>
    public IReadOnlyDictionary<string, int> FailuresByKind(DateTimeOffset? since = null) =>
        Samples
            .Where(s => s.Failed && (since is null || s.StartedAt >= since))
            .GroupBy(s => s.Kind)
            .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>Failures per action, so the per-action table can carry them beside the percentile.</summary>
    /// <remarks>
    /// The first kiosk run failed with `open repository` and `search` both reading "ok" in the table, because
    /// a timeout is excluded from the percentile — so a TOTAL OUTAGE rendered as two healthy rows and one
    /// number above them. The count belongs on the row it describes.
    /// </remarks>
    public IReadOnlyDictionary<string, int> FailuresByAction(DateTimeOffset? since = null, string? kind = null) =>
        Samples
            .Where(s => s.Failed && (since is null || s.StartedAt >= since) && (kind is null || s.Kind == kind))
            .GroupBy(s => s.Action)
            .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>How many distinct users hit a failure, since one wedged user is not an outage.</summary>
    public int UsersAffected(DateTimeOffset? since = null) =>
        Samples
            .Where(s => s.Failed && (since is null || s.StartedAt >= since))
            .Select(s => s.User)
            .Distinct()
            .Count();

    /// <summary>Actions the harness's own shutdown stopped while in flight — counted apart from failures (#2850).</summary>
    public int Canceled(DateTimeOffset? since = null) =>
        Samples.Count(s => s.Canceled && (since is null || s.StartedAt >= since));
}
