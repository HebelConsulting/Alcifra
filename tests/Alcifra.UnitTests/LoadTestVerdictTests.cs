using Alcifra.LoadTest;

namespace Alcifra.UnitTests;

// What the load harness's verdict means (#705, ADR 0700).
//
// Written because calibration produced a report that read PASS-shaped for an action nobody measured, and FAIL
// for fifty milliseconds of noise — both plausible on the screen, both wrong. A verdict is only worth acting on
// if the rule behind it has been seen to say no.
public class LoadTestVerdictTests
{
    private static ScenarioResult Result(
        Dictionary<string, TimeSpan> baseline,
        Dictionary<string, TimeSpan> steady,
        int failures = 0,
        Dictionary<string, int>? failuresByAction = null,
        int usersAffected = 0,
        double generatorCpu = 10,
        bool generatorValid = true,
        int warmUpFailures = 0,
        Pacing? pacing = null,
        Dictionary<string, TimeSpan>? calm = null,
        Dictionary<string, int>? calmCounts = null,
        HostContention? host = null) =>
        // One client kind — these pin the verdict RULE, which is per kind and identical for all of them.
        new("steady10", "http://target", 10, new Dictionary<string, int> { ["browser"] = 10 },
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(16),
            new Dictionary<string, KindResult>
            {
                ["browser"] = new(10, baseline, steady, failuresByAction ?? [], calm, calmCounts),
            },
            pacing ?? Pacing.Realistic, failures, new Dictionary<string, int>(), warmUpFailures, usersAffected,
            [], generatorCpu, generatorValid, HostEvidence: host);

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void A_real_degradation_fails_the_run()
    {
        var result = Result(
            new() { ["search"] = Ms(800) },
            new() { ["search"] = Ms(2400) }); // 3× on an action a person feels

        Assert.False(Report.Passed(result));
        Assert.Contains("**degraded**", Report.Markdown(result), StringComparison.Ordinal);
    }

    [Fact]
    public void A_ratio_on_a_tiny_action_does_not()
    {
        // Calibration's actual numbers: 0.04 s → 0.09 s, which is 2.01× and fifty milliseconds. Failing a run
        // on that teaches everyone to ignore the run.
        var result = Result(
            new() { ["open document"] = Ms(40) },
            new() { ["open document"] = Ms(90) });

        Assert.True(Report.Passed(result));
        Assert.Contains("within noise", Report.Markdown(result), StringComparison.Ordinal);
    }

    [Fact]
    public void Sub_second_jitter_passes_while_a_genuine_multi_second_regression_still_fails()
    {
        // The 2026-12-16 steady30 run: 0 failures, mobile upload 0.28 s → 0.62 s (2.18×, +340 ms). That is a few
        // hundred milliseconds at realistic pacing and must not fail the verdict as if the target degraded.
        var noise = Result(
            new() { ["upload"] = Ms(280), ["open repository"] = Ms(240) },
            new() { ["upload"] = Ms(620), ["open repository"] = Ms(480) });
        var regression = Result(
            new() { ["upload"] = Ms(800) },
            new() { ["upload"] = Ms(2400) }); // 3× and +1.6 s: a person feels this

        Assert.True(Report.Passed(noise));
        var markdown = Report.Markdown(noise);
        Assert.Contains("within noise — +340 ms", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**degraded**", markdown, StringComparison.Ordinal);
        Assert.False(Report.Passed(regression));
        Assert.Contains("**degraded**", Report.Markdown(regression), StringComparison.Ordinal);
    }

    [Fact]
    public void A_degradation_needs_the_ratio_the_floor_and_a_500_ms_increase()
    {
        Assert.False(Report.Degraded(Ms(280), Ms(620)));   // 2.21× but only +340 ms
        Assert.False(Report.Degraded(Ms(250), Ms(700)));   // 2.8× but +450 ms
        Assert.False(Report.Degraded(Ms(250), Ms(750)));   // +500 ms, but 750 ms is under twice the 500 ms baseline floor
        Assert.True(Report.Degraded(Ms(250), Ms(1001)));   // above twice the floor and not explained by the increase alone
        Assert.False(Report.Degraded(Ms(100), Ms(450)));   // ratio 4.5× but steady under the 500 ms floor
        Assert.False(Report.Degraded(Ms(100), Ms(600)));   // +500 ms, but 600 ms is under twice the 500 ms baseline floor
        Assert.True(Report.Degraded(Ms(100), Ms(1001)));   // 10× on the raw ratio, above the floor on both axes
        Assert.False(Report.Degraded(Ms(800), Ms(1500)));  // +700 ms but ratio 1.875×
        Assert.True(Report.Degraded(Ms(800), Ms(2400)));   // 3× and +1600 ms
    }

    [Fact]
    public void An_action_with_no_steady_samples_is_reported_as_such_rather_than_as_zero()
    {
        // Login happens once per user, in warm-up, so steady state holds none. Reported as 0.00 s it read as
        // the FASTEST action in the table — a healthy-looking row for something nobody measured, which is worse
        // than an ugly one.
        var result = Result(new() { ["login"] = Ms(2700) }, steady: []);

        var markdown = Report.Markdown(result);
        Assert.Contains("no steady-state samples", markdown, StringComparison.Ordinal);
        Assert.Contains("ADR 1264", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("0.00 s | 0.00×", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Any_failed_action_fails_the_run_however_fast_everything_was()
    {
        // Latency is the secondary question. An action that did not complete is a person who could not do their
        // work, and no percentile redeems it.
        var result = Result(
            new() { ["upload"] = Ms(900) },
            new() { ["upload"] = Ms(950) },
            failures: 1);

        Assert.False(Report.Passed(result));
    }

    [Fact]
    public void An_action_that_failed_never_reads_as_ok_however_good_its_percentile_is()
    {
        // The first kiosk run's actual shape: an eight-minute outage in which every request either timed out or,
        // if it got through, was fast. Timeouts are excluded from the percentile — a timeout's duration is the
        // ceiling, not a latency — so `open repository` and `search` both rendered "ok" while the site was down,
        // and only a total above the table disagreed. The failure is the more important fact about the row.
        var result = Result(
            new() { ["open repository"] = Ms(1260) },
            new() { ["open repository"] = Ms(500) }, // FASTER than baseline, and still an outage
            failures: 11,
            failuresByAction: new() { ["open repository"] = 11 },
            usersAffected: 10);

        var markdown = Report.Markdown(result);
        Assert.False(Report.Passed(result));
        Assert.Contains("**11 failed**", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("| ok |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_user_failing_is_called_an_outage_rather_than_a_stuck_browser()
    {
        // One user failing repeatedly and all ten failing are different findings, and the first kiosk run could
        // not tell them apart because the samples carried no user id. When the data can answer it, the report
        // must — a reader should not have to re-derive it from a CSV.
        var outage = Result(
            new() { ["search"] = Ms(400) },
            new() { ["search"] = Ms(420) },
            failures: 12,
            failuresByAction: new() { ["search"] = 12 },
            usersAffected: 10);

        var oneStuckBrowser = Result(
            new() { ["search"] = Ms(400) },
            new() { ["search"] = Ms(420) },
            failures: 12,
            failuresByAction: new() { ["search"] = 12 },
            usersAffected: 1);

        Assert.Contains("target being unavailable", Report.Markdown(outage), StringComparison.Ordinal);
        Assert.DoesNotContain("target being unavailable", Report.Markdown(oneStuckBrowser), StringComparison.Ordinal);
        Assert.Contains("across 1 of 10 users", Report.Markdown(oneStuckBrowser), StringComparison.Ordinal);
    }

    [Fact]
    public void A_saturated_generator_makes_the_run_invalid_rather_than_passing()
    {
        // The honesty guard. Everything here looks healthy — and that is exactly the run that must not be
        // published as evidence, because a generator at its limit cannot tell you whose latency it measured.
        var result = Result(
            new() { ["search"] = Ms(800) },
            new() { ["search"] = Ms(820) },
            generatorCpu: 94,
            generatorValid: false);

        Assert.False(Report.Passed(result));

        var markdown = Report.Markdown(result);
        Assert.StartsWith("# Load test — steady10 — INVALID", markdown, StringComparison.Ordinal);
        Assert.Contains("is not evidence about the server", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void An_aggressive_run_passes_when_it_only_got_slower_because_degradation_is_the_point()
    {
        // #837: aggressive pacing exists to drive the target past saturation, so getting slower is the expected
        // outcome — the verdict answers "did it break?", not "did it get slower?". The v0.9.0 kiosk verification
        // failed over exactly this shape: 0 failed actions, 0 5xx, throughput held, two rows merely slower.
        var degraded = Result(
            new() { ["upload"] = Ms(800), ["open document"] = Ms(400) },
            new() { ["upload"] = Ms(3000), ["open document"] = Ms(950) }, // 3.75× and 2.38×
            pacing: Pacing.Aggressive);

        Assert.True(Report.Passed(degraded));
        Assert.Equal("PASS", degraded.Verdict);

        var markdown = Report.Markdown(degraded);
        Assert.Contains("judged the failure mode, not latency", markdown, StringComparison.Ordinal);
        Assert.Contains("degraded — expected under aggressive pacing", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**degraded**", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void An_aggressive_run_still_fails_on_a_failed_action_a_missing_kind_or_an_invalid_generator()
    {
        // The rule is narrower, not a free pass: a failure, a kind nobody measured, and a saturated generator are
        // the three failures the verdict still names under aggressive pacing.
        var baseline = new Dictionary<string, TimeSpan> { ["upload"] = Ms(800) };
        var steady = new Dictionary<string, TimeSpan> { ["upload"] = Ms(3000) };

        Assert.False(Report.Passed(Result(baseline, steady, failures: 1, pacing: Pacing.Aggressive)));
        Assert.False(Report.Passed(Result(new() { ["upload"] = Ms(800) }, [], pacing: Pacing.Aggressive)));
        Assert.False(Report.Passed(Result(baseline, steady, generatorCpu: 94, generatorValid: false, pacing: Pacing.Aggressive)));
    }

    [Fact]
    public void Realistic_pacing_still_fails_on_the_same_degradation_an_aggressive_run_passes()
    {
        // The contrast is the decision: the same numbers stay a FAIL under realistic pacing, where "slower" is a
        // finding about what a person feels.
        var baseline = new Dictionary<string, TimeSpan> { ["upload"] = Ms(800) };
        var steady = new Dictionary<string, TimeSpan> { ["upload"] = Ms(3000) };

        Assert.False(Report.Passed(Result(baseline, steady, pacing: Pacing.Realistic)));
        Assert.Contains("**degraded**", Report.Markdown(Result(baseline, steady, pacing: Pacing.Realistic)), StringComparison.Ordinal);
    }

    [Fact]
    public void An_explicit_non_realistic_pacing_range_is_judged_as_aggressive()
    {
        // Describe() already names every non-realistic range aggressive; the verdict follows the same split rather
        // than inventing a third regime.
        var custom = new Pacing(250, 750);

        Assert.True(custom.IsAggressive);
        Assert.False(custom.IsRealistic);
        Assert.True(Report.Passed(Result(
            new() { ["upload"] = Ms(800) },
            new() { ["upload"] = Ms(3000) },
            pacing: custom)));
    }

    private static readonly HostContention HostStall = new(
        true,
        [new StallWindow(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(-1))],
        PeakLoad1: 19.98,
        MaxSamplerGapSeconds: 17,
        MaxProbeMs: 1802,
        SlowProbes: 4);

    private static readonly HostContention HostClean = new(true, []);

    [Fact]
    public void Host_contention_on_a_passing_calm_run_is_invalid_rather_than_fail()
    {
        // The 2026-12-30 nightly shape: the whole steady p95 breaches (burst-driven), the calm samples pass,
        // and independent host evidence shows the stall windows. That is an environment incident, not a
        // product failure — INVALID, so the attempt workflow retries in the next quiet slot.
        var result = Result(
            new() { ["search"] = Ms(800) },
            new() { ["search"] = Ms(2400) },
            calm: new() { ["search"] = Ms(820) },
            calmCounts: new() { ["search"] = 20 },
            host: HostStall);

        Assert.Equal("INVALID", result.Verdict);
        Assert.Equal("host-contended", result.VerdictReason);
        Assert.False(Report.Passed(result));
        var markdown = Report.Markdown(result);
        Assert.StartsWith("# Load test — steady10 — INVALID", markdown, StringComparison.Ordinal);
        Assert.Contains("host contention", markdown, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Calm p95", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_calm_state_degradation_fails_even_when_host_was_contended()
    {
        // A real product regression survives in the calm samples; a host storm must not turn it into INVALID
        // and let it be retried away.
        var result = Result(
            new() { ["upload"] = Ms(800) },
            new() { ["upload"] = Ms(4000) },
            calm: new() { ["upload"] = Ms(2400) },
            calmCounts: new() { ["upload"] = 20 },
            host: HostStall);

        Assert.Equal("FAIL", result.Verdict);
        Assert.Equal("product-failed", result.VerdictReason);
        Assert.Contains("**degraded**", Report.Markdown(result), StringComparison.Ordinal);
        Assert.Contains("calm-state samples themselves fail", Report.Markdown(result), StringComparison.Ordinal);
    }

    [Fact]
    public void A_clean_calm_run_passes_with_host_evidence_available()
    {
        var result = Result(
            new() { ["upload"] = Ms(800) },
            new() { ["upload"] = Ms(1600) },
            calm: new() { ["upload"] = Ms(820) },
            calmCounts: new() { ["upload"] = 20 },
            host: HostClean);

        Assert.Equal("PASS", result.Verdict);
        Assert.Equal("clean", result.VerdictReason);
        Assert.True(Report.Passed(result));
    }

    [Fact]
    public void Too_few_calm_samples_with_host_evidence_is_invalid()
    {
        // If a storm covers almost the whole steady state, there are not enough calm samples to judge the target.
        var result = Result(
            new() { ["upload"] = Ms(800) },
            new() { ["upload"] = Ms(2400) },
            calm: new() { ["upload"] = Ms(820) },
            calmCounts: new() { ["upload"] = Report.MinimumCalmSamples - 1 },
            host: HostStall);

        Assert.Equal("INVALID", result.Verdict);
        Assert.Equal("host-contended", result.VerdictReason);
        // The report must not claim a calm verdict it never had samples for (2026-12-31 v0.88.0 rehearsal).
        var markdown = Report.Markdown(result);
        Assert.Contains("too few calm samples", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("calm-state verdict passed", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_actions_fail_even_with_a_passing_calm_state_and_host_evidence()
    {
        var result = Result(
            new() { ["upload"] = Ms(800) },
            new() { ["upload"] = Ms(1600) },
            failures: 1,
            calm: new() { ["upload"] = Ms(820) },
            calmCounts: new() { ["upload"] = 20 },
            host: HostStall);

        Assert.Equal("FAIL", result.Verdict);
        Assert.Equal("product-failed", result.VerdictReason);
    }

    [Fact]
    public void Host_contention_detector_reads_load_gaps_and_slow_probes()
    {
        var dir = Directory.CreateTempSubdirectory("bench-host-");
        try
        {
            var from = new DateTimeOffset(2026, 12, 30, 4, 40, 0, TimeSpan.Zero);
            var until = from.AddMinutes(15);
            var system = Path.Combine(dir.FullName, "samples-system.csv");
            File.WriteAllText(system, string.Join("\n",
                "timestamp,load1,load5,load15",
                "2026-12-30T04:40:00Z,0.4,0.4,0.4",
                "2026-12-30T04:42:00Z,9.5,4.0,3.0",   // load1 >= 8: attribution evidence only
                "2026-12-30T04:45:00Z,0.4,0.4,0.4")); // 3-minute gap: attribution evidence only
            var probe = Path.Combine(dir.FullName, "health-probe.csv");
            File.WriteAllText(probe, string.Join("\n",
                "timestamp,status,elapsed_ms,error",
                "2026-12-30T04:41:00Z,200,82.0,",
                "2026-12-30T04:43:00Z,200,1802.0,"));

            var evidence = HostContentionDetector.Read(system, probe, from, until);

            Assert.True(evidence.Available);
            Assert.True(evidence.Contended);
            Assert.True(evidence.HasHostWideSignals);
            Assert.True(evidence.PeakLoad1 >= 9.5);
            Assert.True(evidence.MaxSamplerGapSeconds >= 170);
            Assert.True(evidence.MaxProbeMs >= 1802);
            Assert.Equal(1, evidence.SlowProbes);
            Assert.True(evidence.Overlaps(from.AddMinutes(3), from.AddMinutes(3).AddSeconds(5)));
            Assert.False(evidence.Overlaps(from.AddMinutes(2), from.AddMinutes(2).AddSeconds(5)));
            Assert.False(evidence.Overlaps(until.AddMinutes(5), until.AddMinutes(6)));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Host_wide_load_and_sampler_gaps_without_a_slow_probe_are_NOT_contention()
    {
        // The night 2026-12-30 attempt b shape (#3134): a neighbour's burst raised host-wide load1 and paused
        // the sampler, while every health probe stayed fast. Host-wide evidence alone must not invalidate a
        // clean run (ADR 1293).
        var dir = Directory.CreateTempSubdirectory("bench-host-");
        try
        {
            var from = new DateTimeOffset(2026, 12, 30, 4, 40, 0, TimeSpan.Zero);
            var until = from.AddMinutes(15);
            var system = Path.Combine(dir.FullName, "samples-system.csv");
            File.WriteAllText(system, string.Join("\n",
                "timestamp,load1,load5,load15",
                "2026-12-30T04:40:00Z,0.4,0.4,0.4",
                "2026-12-30T04:42:00Z,9.5,4.0,3.0",
                "2026-12-30T04:45:00Z,0.4,0.4,0.4"));
            var probe = Path.Combine(dir.FullName, "health-probe.csv");
            File.WriteAllText(probe, string.Join("\n",
                "timestamp,status,elapsed_ms,error",
                "2026-12-30T04:41:00Z,200,82.0,",
                "2026-12-30T04:43:00Z,200,120.0,"));

            var evidence = HostContentionDetector.Read(system, probe, from, until);

            Assert.True(evidence.Available);
            Assert.False(evidence.Contended);
            Assert.True(evidence.HasHostWideSignals);
            Assert.Empty(evidence.Windows);
            Assert.True(evidence.PeakLoad1 >= 9.5);
            Assert.True(evidence.MaxSamplerGapSeconds >= 170);
            Assert.Equal(0, evidence.SlowProbes);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Host_wide_evidence_alone_does_not_make_a_clean_run_invalid()
    {
        var host = new HostContention(
            true, [], PeakLoad1: 11.94, MaxSamplerGapSeconds: 6.0, MaxProbeMs: 176, SlowProbes: 0);
        var result = Result(
            new() { ["upload"] = Ms(800) },
            new() { ["upload"] = Ms(1600) },
            calm: new() { ["upload"] = Ms(1600) },
            calmCounts: new() { ["upload"] = 20 },
            host: host);

        Assert.Equal("PASS", result.Verdict);
        Assert.Equal("clean", result.VerdictReason);
        var markdown = Report.Markdown(result);
        Assert.StartsWith("# Load test — steady10 — PASS", markdown, StringComparison.Ordinal);
        Assert.Contains("Host-wide signals were observed", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("This run is INVALID", markdown, StringComparison.Ordinal);
    }
}
