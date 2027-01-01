using System.Globalization;
using System.Text;

namespace Alcifra.LoadTest;

/// <summary>One client kind's part of a scenario: its users, its yardstick and its own steady state.</summary>
/// <param name="Baseline">Per-action p95 measured by ONE user of this kind, alone, at run start.</param>
/// <param name="Steady">
/// Per-action p95 during steady state. An action absent from this map produced NO steady-state samples and is
/// reported as such rather than as a zero — see the verdict rule.
/// </param>
public sealed record KindResult(
    int Users,
    IReadOnlyDictionary<string, TimeSpan> Baseline,
    IReadOnlyDictionary<string, TimeSpan> Steady,
    IReadOnlyDictionary<string, int> FailuresByAction,
    /// <summary>
    /// Per-action p95 of the calm samples — steady-state attempts that do not overlap a host-contention window.
    /// Null on a run without host artefacts (the verdict then uses <see cref="Steady"/> as before).
    /// </summary>
    IReadOnlyDictionary<string, TimeSpan>? CalmSteady = null,
    /// <summary>The number of completed calm samples per action; a tiny number is not enough to judge.</summary>
    IReadOnlyDictionary<string, int>? CalmCounts = null)
{
    /// <summary>The p95 the realistic verdict is judged on.</summary>
    public IReadOnlyDictionary<string, TimeSpan> VerdictSteady => CalmSteady ?? Steady;
}

/// <summary>What a scenario concluded, and the evidence for it (#705).</summary>
public sealed record ScenarioResult(
    string Scenario,
    string Target,
    int Users,
    IReadOnlyDictionary<string, int> Mix,
    DateTimeOffset StartedAt,
    TimeSpan Duration,
    IReadOnlyDictionary<string, KindResult> Kinds,
    Pacing Pacing,
    int Failures,
    IReadOnlyDictionary<string, int> FailuresByKind,
    /// <summary>
    /// Failures BEFORE steady state. Reported rather than dropped: excluding a warm-up sample from a
    /// percentile is right (cold start is not latency), but excluding a warm-up FAILURE discards evidence —
    /// and in #754 it discarded the most telling evidence there was. Every user failed within the first 50
    /// seconds, at almost no load, which is what most cleanly rules out saturation; the report said 70 while
    /// its own CSV held 80, and the ten it withheld were the interesting ones.
    /// </summary>
    int WarmUpFailures,
    int UsersAffected,
    IReadOnlyList<string> FailureExamples,
    double GeneratorPeakCpu,
    bool GeneratorValid,
    /// <summary>
    /// In-flight actions the harness's own shutdown cancelled after the steady state ended. Reported apart from
    /// failures and not counted in the verdict (#2850): the harness stopped them, not the target.
    /// </summary>
    int CanceledAtShutdown = 0,
    /// <summary>
    /// When steady state began and ended (UTC), recorded so the analysis can read the steady window from the
    /// record instead of re-deriving it from the measure log (#3003, 2026-12-27 analysis): the calm/burst views
    /// of the nightly analysis filter logs and samples to exactly this span. Optional so records written before
    /// the field existed stay readable.
    /// </summary>
    DateTimeOffset? SteadyFrom = null,
    DateTimeOffset? SteadyUntil = null,
    /// <summary>
    /// Independent host-side evidence for this scenario's steady window (#3003). Null/unavailable on a run
    /// without sampler files (local calibration); present on every kiosk night.
    /// </summary>
    HostContention? HostEvidence = null)
{
    /// <summary>The verdict as ONE word, for the JSON beside the markdown — the trend reads it rather than
    /// re-deriving the rule from percentiles in another language.</summary>
    public string Verdict =>
        !GeneratorValid ? "INVALID"
        : Report.ProductFailed(this) ? "FAIL"
        : Report.HostInvalid(this) ? "INVALID"
        : "PASS";

    /// <summary>Why the verdict is what it is, so the attempt workflow can retry only a host-contended run.</summary>
    public string VerdictReason =>
        !GeneratorValid ? "generator-saturated"
        : Report.ProductFailed(this) ? "product-failed"
        : Report.HostInvalid(this) ? "host-contended"
        : "clean";
}

/// <summary>
/// Writes the run up: a markdown verdict a person reads, and a CSV of every timed action.
/// </summary>
/// <remarks>
/// Both, deliberately. The markdown answers the question that was asked; the CSV is what lets somebody
/// disagree with the answer — the raw samples, so a reader can re-percentile them, plot them, or notice that
/// one action carried the whole result. A verdict without its evidence is an opinion.
/// </remarks>
public static class Report
{
    /// <summary>PASS iff nothing failed and no action's p95 exceeded twice its own kind's baseline by a measurable
    /// margin (#705's rule, recalibrated by #2854).</summary>
    public const double SteadyP95Multiple = 2.0;

    /// <summary>
    /// Below this steady p95, a ratio is not evidence of anything and is not allowed to decide the verdict.
    /// </summary>
    /// <remarks>
    /// A purely relative rule breaks down when the baseline is tiny: calibration produced "open document"
    /// 0.04 s → 0.09 s, a 2.01× that failed the run over FIFTY MILLISECONDS, and the 2026-12-16 steady30 run
    /// failed with 0 failures on mobile upload 0.28 s → 0.62 s (2.18×, +340 ms) — a few hundred milliseconds of
    /// sub-second jitter at realistic pacing. The ratio is still SHOWN for such an action, so a reader can see a
    /// trend forming; it just cannot fail the run on its own. Raised from 250 ms by #2854.
    /// </remarks>
    public static readonly TimeSpan RatioFloor = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// An absolute increase smaller than this is not enough to fail the run, however large the ratio (#2854):
    /// 0.28 s → 0.62 s is +340 ms, while a genuine multi-second regression is measured in seconds.
    /// </summary>
    public static readonly TimeSpan MinimumIncrease = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// A baseline below this is treated as this large for the ratio test, so a flukily fast single-user sample
    /// (open document 40 ms, one upload 250 ms) cannot manufacture a 4× ratio on sub-second jitter. The absolute
    /// increase floor still decides anything visibly slower.
    /// </summary>
    public static readonly TimeSpan BaselineFloor = TimeSpan.FromMilliseconds(500);

    /// <summary>At least this many calm samples per action are needed for a calm verdict to be evidence.</summary>
    public const int MinimumCalmSamples = 5;

    /// <summary>Whether an action's steady p95 is a degradation worth failing over: above the floor, more than
    /// twice its effective baseline (floored at <see cref="BaselineFloor"/>), AND at least a 500 ms absolute increase.</summary>
    public static bool Degraded(TimeSpan baseline, TimeSpan steady) =>
        steady > RatioFloor
        && baseline > TimeSpan.Zero
        && steady > (baseline < BaselineFloor ? BaselineFloor : baseline) * SteadyP95Multiple
        && steady - baseline >= MinimumIncrease;

    /// <summary>
    /// Whether the target itself failed: a failed action, an unmeasured kind, or (under realistic pacing) a
    /// degradation on the calm samples. It does not depend on host contention — a product regression seen in
    /// the calm samples is a FAIL even while the host was also stalling.
    /// </summary>
    public static bool ProductFailed(ScenarioResult result) =>
        result.Failures > 0
        // A kind that produced NO steady sample never got in (its logins failed during warm-up, and warm-up
        // failures are deliberately kept out of the count above) — that is never a PASS.
        || result.Kinds.Values.Any(kind => kind.Steady.Count == 0)
        || (!result.Pacing.IsAggressive
            && result.Kinds.Values.Any(kind => kind.VerdictSteady.Any(kv =>
                kind.Baseline.TryGetValue(kv.Key, out var baseline) && Degraded(baseline, kv.Value))));

    /// <summary>
    /// Whether the run is INVALID because of host contention: a slow or failed health probe (the only kind of
    /// stall window since ADR 1293) overlapped the steady state, or stall windows left too few calm samples to
    /// judge the target.
    /// </summary>
    public static bool HostInvalid(ScenarioResult result) =>
        result.GeneratorValid
        && result.HostEvidence is { Available: true } evidence
        && (evidence.Contended || !HasEnoughCalmSamples(result));

    public static bool HasEnoughCalmSamples(ScenarioResult result) =>
        result.Kinds.Values.All(kind => kind.Steady.All(kv =>
            kind.CalmSteady is not null
            && kind.CalmSteady.ContainsKey(kv.Key)
            && (kind.CalmCounts is null
                || (kind.CalmCounts.TryGetValue(kv.Key, out var count) && count >= MinimumCalmSamples))));

    // A realistic run answers "what does a person feel?", so degradation on the calm samples fails it, while
    // host-contended runs are INVALID (retried by the workflow). An AGGRESSIVE run exists to drive the target to
    // saturation on purpose: getting slower is what it was run FOR, and the only question its verdict can answer
    // is "did it BREAK?" — so degradation stays in the table as information and only a failed action (a 5xx a
    // client met is one), a kind with no steady samples, an invalid generator or host contention decides the
    // verdict (#837, ADR 1257).
    public static bool Passed(ScenarioResult result) => result.Verdict == "PASS";

    public static string Markdown(ScenarioResult r)
    {
        var sb = new StringBuilder();
        var verdict = r.Verdict;

        sb.AppendLine(CultureInfo.InvariantCulture, $"# Load test — {r.Scenario} — {verdict}");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Target**: {r.Target}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Users**: {r.Users} ({Mix.Describe(r.Mix)})");
        // Without this line two runs are not comparable and nothing on the page says so.
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Pacing**: {r.Pacing.Describe()}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Started**: {r.StartedAt:u}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Duration**: {r.Duration:hh\\:mm\\:ss}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- **Generator CPU**: peak {r.GeneratorPeakCpu:F0}% ({(r.GeneratorValid ? "within limits" : $"OVER {GeneratorLoad.InvalidAbovePercent:F0}% — this run is not evidence about the server")})");
        sb.AppendLine();

        if (!r.GeneratorValid)
        {
            // First, before any number: a reader who skims must not carry away a latency figure from a run that
            // cannot support one.
            sb.AppendLine("> **This run is INVALID.** The generator saturated its own CPU, so rising latency here");
            sb.AppendLine("> is indistinguishable from the generator queueing on itself. Re-run on a bigger machine,");
            sb.AppendLine("> or with fewer browser users, before drawing any conclusion about the target.");
            sb.AppendLine();
        }
        else if (r.VerdictReason == "host-contended")
        {
            // Host stalls are not the product's failure. State the evidence before any number, so the reader
            // knows why the run is not judged against the target.
            sb.AppendLine("> **This run is INVALID: host contention.** The runner health probe found");
            sb.AppendLine($"> {r.HostEvidence?.Windows.Count ?? 0} slow or failed probe stall window(s) in the steady state");
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"> (peak load1 {r.HostEvidence?.PeakLoad1:F2}, max sampler gap {r.HostEvidence?.MaxSamplerGapSeconds:F1} s, max probe {r.HostEvidence?.MaxProbeMs:F0} ms; {r.HostEvidence?.SlowProbes ?? 0} slow probe(s)).");
            // Say what was actually judged: host windows can cover the whole steady state, and then there is no
            // calm sample to pass judgement on (seen on the 2026-12-31 v0.88.0 rehearsal).
            sb.AppendLine(HasEnoughCalmSamples(r)
                ? "> The calm-state verdict passed, so this is an environment incident, not a product regression;"
                : "> Host stalls left too few calm samples to judge the target, so this is an environment incident, not a product regression;");
            sb.AppendLine("> the attempt workflow retries in the next quiet slot.");
            sb.AppendLine();
        }
        else if (r.HostEvidence is { Contended: true })
        {
            sb.AppendLine("> **Host contention was observed during this run**, but the calm-state samples themselves fail");
            sb.AppendLine("> the verdict — a product regression is judged on the calm samples, so the run is FAIL rather than");
            sb.AppendLine("> INVALID.");
            sb.AppendLine();
        }
        else if (r.HostEvidence is { HasHostWideSignals: true } wide)
        {
            // #3134 (ADR 1293): host-wide load1 and sampler gaps are attribution evidence, not stall windows.
            sb.AppendLine("> **Host-wide signals were observed during this run**");
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"> (peak load1 {wide.PeakLoad1:F2}, max sampler gap {wide.MaxSamplerGapSeconds:F1} s), but no health probe was slow or failed;");
            sb.AppendLine("> they are recorded as attribution evidence only and do not change the verdict.");
            sb.AppendLine();
        }

        if (r.Pacing.IsAggressive)
        {
            // Before the numbers, because an aggressive report read as ordinary latency is alarming and wrong:
            // degradation is expected here, and the verdict is about the failure mode alone (#837, ADR 1257).
            sb.AppendLine("> **This run judged the failure mode, not latency.** Aggressive pacing drives the target past");
            sb.AppendLine("> saturation on purpose, so an action slower than its baseline is expected and does not fail the");
            sb.AppendLine("> run. A failed action (including a 5xx response a client met) or a client kind with no");
            sb.AppendLine("> steady-state samples still does.");
            sb.AppendLine();
        }

        // Named, not hidden. The window is stated on the line itself, so this number can no longer be compared
        // against the CSV's total and read as a discrepancy (#754).
        var affected = r.Failures > 0
            ? string.Create(CultureInfo.InvariantCulture, $" — across {r.UsersAffected} of {r.Users} users")
            : string.Empty;
        var warmUp = r.WarmUpFailures > 0
            ? string.Create(CultureInfo.InvariantCulture, $", plus {r.WarmUpFailures} during warm-up")
            : string.Empty;
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- **Failed actions**: {r.Failures} in steady state{affected}{warmUp}");

        if (r.CanceledAtShutdown > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- **Canceled at shutdown**: {r.CanceledAtShutdown} in-flight action(s) stopped by the harness when steady state ended — not counted as failures");
        }

        if (r.WarmUpFailures > 0)
        {
            sb.AppendLine();
            sb.AppendLine(
                $"> {r.WarmUpFailures} action(s) also failed BEFORE steady state and are excluded from the "
                + "verdict above. That exclusion is deliberate for percentiles and questionable for failures: "
                + "something failing at warm-up load is failing when the target is least busy, which argues "
                + "against saturation rather than for it. The CSV carries them.");
        }
        foreach (var example in r.FailureExamples.Take(5))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {example}");
        }

        if (r.Failures > 0 && r.UsersAffected >= r.Users)
        {
            // EVERY user failing is a different finding from one user failing repeatedly: the first is an
            // outage, the second is a stuck browser. The first kiosk run could not tell them apart, because
            // the samples carried no user — so when the answer is available, the report states it.
            sb.AppendLine();
            sb.AppendLine("> Every simulated user hit a failure, so this is the target being unavailable rather");
            sb.AppendLine("> than one client getting stuck. Check the server's own logs for the window above.");
        }

        // One table per client kind: the same logical action costs differently on a browser and on a native
        // client (one renders, the other does not), so a pooled percentile would compare two different things.
        var showCalm = r.Kinds.Values.Any(kind => kind.CalmSteady is not null);
        foreach (var (kind, result) in r.Kinds.OrderBy(kv => Mix.Order(kv.Key)))
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"## {kind} users ({result.Users})");
            sb.AppendLine();
            sb.AppendLine(showCalm
                ? "| Action | Baseline p95 | Steady p95 | Calm p95 | Ratio | Failures | Verdict |"
                : "| Action | Baseline p95 | Steady p95 | Ratio | Failures | Verdict |");
            sb.AppendLine(showCalm ? "|---|---:|---:|---:|---:|---:|:--|" : "|---|---:|---:|---:|---:|:--|");

            foreach (var action in result.Baseline.Keys.Union(result.Steady.Keys).Union(result.FailuresByAction.Keys).Order())
            {
                result.Baseline.TryGetValue(action, out var baseline);
                result.FailuresByAction.TryGetValue(action, out var failed);
                var failures = failed == 0 ? "—" : failed.ToString(CultureInfo.InvariantCulture);

                // NO STEADY SAMPLES is its own answer, never a zero. Login is the standing example: every user signs
                // in once, during warm-up, so steady state contains none — and reporting that as "0.00 s, within 2×"
                // is a healthy-looking row for an action nobody measured. It read exactly that way in calibration.
                if (!result.Steady.TryGetValue(action, out var steady))
                {
                    if (showCalm)
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture,
                            $"| {action} | {baseline.TotalSeconds:F2} s | — | — | — | {failures} | no steady-state samples |");
                    }
                    else
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture,
                            $"| {action} | {baseline.TotalSeconds:F2} s | — | — | {failures} | no steady-state samples |");
                    }
                    continue;
                }

                if (baseline <= TimeSpan.Zero)
                {
                    if (showCalm)
                    {
                        var calmText = result.CalmSteady?.TryGetValue(action, out var calmNoBase) == true
                            ? calmNoBase.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture) + " s"
                            : "—";
                        sb.AppendLine(CultureInfo.InvariantCulture,
                            $"| {action} | — | {steady.TotalSeconds:F2} s | {calmText} | — | {failures} | no baseline |");
                    }
                    else
                    {
                        sb.AppendLine(CultureInfo.InvariantCulture,
                            $"| {action} | — | {steady.TotalSeconds:F2} s | — | {failures} | no baseline |");
                    }
                    continue;
                }

                var judgedSteady = result.VerdictSteady.TryGetValue(action, out var calm) ? calm : steady;
                var ratio = judgedSteady.TotalMilliseconds / baseline.TotalMilliseconds;
                var effectiveBaseline = baseline < BaselineFloor ? BaselineFloor : baseline;

                // A row with FAILURES is never "ok", whatever its percentile says. A timeout is excluded from the
                // percentile (its duration is a ceiling, not a latency), so on the first kiosk run an eight-minute
                // outage rendered as two rows reading "ok" with a failure count only in the summary above. The
                // failure is the more important fact about the row, so it wins the verdict cell.
                var note = failed > 0
                    ? $"**{failed} failed**"
                    : !Degraded(baseline, judgedSteady)
                        ? (judgedSteady - baseline < MinimumIncrease
                            ? $"within noise — +{(judgedSteady - baseline).TotalMilliseconds:F0} ms is under the {MinimumIncrease.TotalMilliseconds:F0} ms increase floor"
                            : judgedSteady <= RatioFloor
                                ? $"within noise — {judgedSteady.TotalSeconds:F2} s is under the {RatioFloor.TotalMilliseconds:F0} ms steady floor"
                                : judgedSteady <= effectiveBaseline * SteadyP95Multiple
                                    ? $"within noise — the {BaselineFloor.TotalMilliseconds:F0} ms baseline floor tames the ratio"
                                    : "ok")
                        : r.Pacing.IsAggressive
                            ? "degraded — expected under aggressive pacing"
                            : "**degraded**";

                var calmCell = showCalm
                    ? $" {(result.CalmSteady?.TryGetValue(action, out var calmValue) == true ? calmValue.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture) + " s" : "—")} |"
                    : string.Empty;
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"| {action} | {baseline.TotalSeconds:F2} s | {steady.TotalSeconds:F2} s |{calmCell} {ratio:F2}× | {failures} | {note} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("The baseline is measured by ONE user of each kind at the start of this same run, against this same");
        sb.AppendLine("target — so it stays valid across hardware and dataset changes, and there are no absolute");
        sb.AppendLine("thresholds to go stale. It does carry cold-start cost (first render, WASM boot), so an");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"action getting *faster* under load is normal rather than suspicious. Baseline values below {BaselineFloor.TotalMilliseconds:F0} ms are treated as {BaselineFloor.TotalMilliseconds:F0} ms for the ratio test, so a tiny sample cannot manufacture a large ratio on noise.");
        if (showCalm)
        {
            sb.AppendLine();
            sb.AppendLine("The **Calm p95** column excludes samples overlapping a health-probe stall window (a slow or failed probe); the verdict is judged on it. Host-wide load1 spikes and sampler gaps are attribution evidence only and do not exclude samples (ADR 1293). A run with a probe stall window and a passing calm verdict is INVALID and retried, while a calm-state degradation is FAIL.");
        }
        if (r.Kinds.Values.Any(kind => kind.Baseline.ContainsKey("login")))
        {
            sb.AppendLine();
            sb.AppendLine("**Login is measured once per user during warm-up; steady state holds no login samples by design**");
            sb.AppendLine("(ADR 1264, #3028). Steady state measures signed-in work; a sign-in regression under load needs a");
            sb.AppendLine("dedicated auth scenario rather than being mixed into this workload.");
        }
        if (r.Pacing.IsAggressive)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"A steady p95 above {RatioFloor.TotalMilliseconds:F0} ms, more than twice its baseline, and risen by at least {MinimumIncrease.TotalMilliseconds:F0} ms is labelled *degraded* — under this pacing that is the expected outcome and stays information; only a failed action decides the verdict.");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"An action fails the run only when its steady p95 is above {RatioFloor.TotalMilliseconds:F0} ms, exceeds twice its baseline, and has risen by at least {MinimumIncrease.TotalMilliseconds:F0} ms; smaller changes are shown but cannot fail the run — at that size a ratio is noise wearing a percentage.");
        }
        return sb.ToString();
    }

    /// <summary>
    /// The run as DATA — the same verdict the markdown states, machine-readable: the published benchmark report
    /// (docs/benchmark, #2634) is compiled from this file, so the numbers a reader sees are the run's own and never
    /// retyped.
    /// </summary>
    public static string Json(ScenarioResult result) =>
        System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        });

    /// <summary>Every timed attempt, so the verdict above can be checked rather than believed.</summary>
    public static string Csv(IEnumerable<ActionSample> samples)
    {
        // `user` is here so a reader can tell an outage from one stuck browser — see ActionSample.User; `kind` so a
        // failure is attributable to the client that met it.
        var sb = new StringBuilder("started_at,kind,user,action,duration_ms,failed,canceled,error,phases_ms,correlation_id\n");
        foreach (var s in samples)
        {
            var error = (s.Error ?? string.Empty).Replace('"', '\'').Replace(',', ';');
            var phases = (s.Phases ?? string.Empty).Replace('"', '\'');
            var correlation = (s.CorrelationId ?? string.Empty).Replace('"', '\'');
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"{s.StartedAt:O},{s.Kind},{s.User},{s.Action},{s.Duration.TotalMilliseconds:F0},{(s.Failed ? 1 : 0)},{(s.Canceled ? 1 : 0)},\"{error}\",\"{phases}\",{correlation}");
        }

        return sb.ToString();
    }
}
