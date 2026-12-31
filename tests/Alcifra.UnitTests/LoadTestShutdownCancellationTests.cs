using Alcifra.LoadTest;

namespace Alcifra.UnitTests;

// The benchmark's shutdown must not count the harness's own cancellation as a target failure (#2850).
//
// The 2026-12-16 steady60 run reported five failed actions that were all in flight in the last second of steady
// state and cancelled by `stop.CancelAsync()` — a measurement artefact that inflates failures and could hide a real
// failure in a later run. Shutdown cancellations are now counted and reported apart ("canceled at shutdown"),
// genuine cancellations stay failures, and in-flight actions get a grace period to finish first.
public sealed class LoadTestShutdownCancellationTests
{
    [Fact]
    public async Task A_shutdown_cancellation_is_counted_apart_and_not_as_a_target_failure()
    {
        var log = new ActionLog();
        using var scheduling = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = Task.Run(async () =>
        {
            await log.TimeAsync("open repository", "desktop", 3, async () =>
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, stopping.Token);
            }, stopping.Token);
        });

        await started.Task;
        await SteadyShutdown.DrainAsync([loop], scheduling, stopping, TimeSpan.FromMilliseconds(50));

        var sample = Assert.Single(log.Samples);
        Assert.True(sample.Canceled);
        Assert.False(sample.Failed);
        Assert.Equal(0, log.Failures());
        Assert.Equal(0, log.UsersAffected());
        Assert.Equal(1, log.Canceled());
        Assert.Null(log.P95("open repository"));
    }

    [Fact]
    public async Task An_action_that_finishes_within_the_grace_period_is_a_real_sample()
    {
        var log = new ActionLog();
        using var scheduling = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var loop = Task.Run(() => log.TimeAsync("search", "browser", 1, () => Task.Delay(20), stopping.Token));

        await SteadyShutdown.DrainAsync([loop], scheduling, stopping, TimeSpan.FromSeconds(5));

        var sample = Assert.Single(log.Samples);
        Assert.False(sample.Failed);
        Assert.False(sample.Canceled);
        Assert.False(stopping.IsCancellationRequested);
        Assert.Equal(0, log.Canceled());
    }

    [Fact]
    public async Task A_failed_action_carries_the_inner_causes_beside_the_outer_line()
    {
        var log = new ActionLog();
        var failure = new HttpRequestException(
            "An error occurred while sending the request.", new IOException("Connection reset by peer"));

        var sample = await log.TimeAsync("search", "desktop", 4, () => Task.FromException(failure));

        Assert.True(sample.Failed);
        Assert.Contains("An error occurred while sending the request.", sample.Error);
        Assert.Contains("Connection reset by peer", sample.Error);
    }

    [Fact]
    public async Task A_cancellation_the_harness_did_not_trigger_is_still_a_failure()
    {
        var log = new ActionLog();
        using var stop = new CancellationTokenSource();

        var sample = await log.TimeAsync(
            "search", "mobile", 4, () => Task.FromException(new OperationCanceledException("the client timed out")), stop.Token);

        Assert.True(sample.Failed);
        Assert.False(sample.Canceled);
        Assert.Equal(1, log.Failures());
        Assert.Equal(0, log.Canceled());
    }

    [Fact]
    public void The_report_lists_shutdown_cancellations_separately_and_still_passes()
    {
        var result = new ScenarioResult(
            "steady10", "http://target", 10, new Dictionary<string, int> { ["browser"] = 10 },
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(16),
            new Dictionary<string, KindResult>
            {
                ["browser"] = new(
                    10,
                    new Dictionary<string, TimeSpan> { ["search"] = TimeSpan.FromMilliseconds(400) },
                    new Dictionary<string, TimeSpan> { ["search"] = TimeSpan.FromMilliseconds(420) },
                    new Dictionary<string, int>()),
            },
            Pacing.Realistic, 0, new Dictionary<string, int>(), 0, 0, [], 10, true, CanceledAtShutdown: 5);

        Assert.True(Report.Passed(result));
        var markdown = Report.Markdown(result);
        Assert.Contains("**Failed actions**: 0 in steady state", markdown, StringComparison.Ordinal);
        Assert.Contains("**Canceled at shutdown**: 5", markdown, StringComparison.Ordinal);
        Assert.Contains("not counted as failures", markdown, StringComparison.Ordinal);
        Assert.Contains("\"canceledAtShutdown\": 5", Report.Json(result), StringComparison.Ordinal);
    }

    [Fact]
    public void The_samples_csv_names_the_canceled_column()
    {
        var csv = Report.Csv(
        [
            new ActionSample("open repository", "desktop", 3, DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(80),
                Failed: false, Error: "canceled at shutdown", Canceled: true),
        ]);

        Assert.Contains("failed,canceled,error", csv, StringComparison.Ordinal);
        Assert.Contains(",0,1,\"canceled at shutdown\"", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void The_samples_csv_carries_phase_timings_and_correlation_id()
    {
        var csv = Report.Csv(
        [
            new ActionSample("upload", "desktop", 2, DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(120),
                Failed: false, Phases: "create_document=10;finalize=80", CorrelationId: "desktop-2-abc"),
        ]);

        Assert.Contains("phases_ms,correlation_id", csv, StringComparison.Ordinal);
        Assert.Contains("\"create_document=10;finalize=80\",desktop-2-abc", csv, StringComparison.Ordinal);
    }
}
