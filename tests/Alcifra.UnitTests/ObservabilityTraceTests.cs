using Alcifra.Api.Startup;
using Alcifra.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;

namespace Alcifra.UnitTests;

// The two diagnostics added for the benchmark's stall analysis (#3003, 2026-12-24): per-instance pool counters
// and a scheduling-delay heartbeat. The clock-driven loops are thin over these parts, which are what the
// verdicts will be built from.
public class ObservabilityTraceTests
{
    [Fact]
    public void The_pool_observation_counts_open_and_checked_out_connections_and_keeps_peaks_until_the_snapshot()
    {
        var observation = new DatabasePoolObservation();

        observation.OpenStarted();
        observation.OpenStarted();
        var peak = observation.TakeSnapshot();
        Assert.Equal((0, 0, 2, 2), (peak.Busy, peak.BusyMax, peak.Waiting, peak.WaitingMax));

        // One open completes and is checked out; the other is still waiting. The waiting peak still reports 2:
        // the interval began with both in flight.
        observation.Opened(TimeSpan.FromMilliseconds(40));
        var oneOpen = observation.TakeSnapshot();
        Assert.Equal((1, 1, 1, 2), (oneOpen.Busy, oneOpen.BusyMax, oneOpen.Waiting, oneOpen.WaitingMax));
        Assert.Equal(40, oneOpen.MaxOpenMs, 3);

        // The second open FAILS: nothing is checked out for it, and its wait is still recorded in the maximum.
        // The waiting peak of 1 is the one open in flight when this interval began.
        observation.OpenFailed(TimeSpan.FromMilliseconds(90));
        var bothDone = observation.TakeSnapshot();
        Assert.Equal((1, 1, 0, 1), (bothDone.Busy, bothDone.BusyMax, bothDone.Waiting, bothDone.WaitingMax));
        Assert.Equal(90, bothDone.MaxOpenMs, 3);

        // Closing returns the checked-out connection. That snapshot still reports BusyMax 1 (the interval began
        // with one checked out); the next one starts from zero.
        observation.Closed();
        var closed = observation.TakeSnapshot();
        Assert.Equal((0, 1, 0, 0, 0), (closed.Busy, closed.BusyMax, closed.Waiting, closed.WaitingMax, (int)closed.MaxOpenMs));
        var quiet = observation.TakeSnapshot();
        Assert.Equal((0, 0, 0, 0, 0), (quiet.Busy, quiet.BusyMax, quiet.Waiting, quiet.WaitingMax, (int)quiet.MaxOpenMs));
    }

    [Fact]
    public void The_trace_intervals_default_and_read_the_diagnostics_section()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), SchedulingDelayHeartbeat.IntervalFrom(empty));
        Assert.Equal(TimeSpan.FromMilliseconds(500), SchedulingDelayHeartbeat.WarningThresholdFrom(empty));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), DatabasePoolSampler.IntervalFrom(empty));

        var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Diagnostics:HeartbeatIntervalMs"] = "250",
            ["Diagnostics:SchedulingDelayWarningMs"] = "100",
            ["Diagnostics:DatabasePoolSampleIntervalMs"] = "2000",
        }).Build();
        Assert.Equal(TimeSpan.FromMilliseconds(250), SchedulingDelayHeartbeat.IntervalFrom(configured));
        Assert.Equal(TimeSpan.FromMilliseconds(100), SchedulingDelayHeartbeat.WarningThresholdFrom(configured));
        Assert.Equal(TimeSpan.FromMilliseconds(2000), DatabasePoolSampler.IntervalFrom(configured));

        var invalid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Diagnostics:HeartbeatIntervalMs"] = "0",
            ["Diagnostics:SchedulingDelayWarningMs"] = "-1",
            ["Diagnostics:DatabasePoolSampleIntervalMs"] = "-5",
        }).Build();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), SchedulingDelayHeartbeat.IntervalFrom(invalid));
        Assert.Equal(TimeSpan.FromMilliseconds(500), SchedulingDelayHeartbeat.WarningThresholdFrom(invalid));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), DatabasePoolSampler.IntervalFrom(invalid));
    }

    [Fact]
    public void A_heartbeat_tick_reports_only_when_the_lateness_reaches_the_threshold()
    {
        var interval = TimeSpan.FromSeconds(1);
        var threshold = TimeSpan.FromMilliseconds(500);

        Assert.False(SchedulingDelayHeartbeat.IsLate(TimeSpan.FromMilliseconds(1015), interval, threshold)); // timer jitter
        Assert.False(SchedulingDelayHeartbeat.IsLate(TimeSpan.FromMilliseconds(1499), interval, threshold));
        Assert.True(SchedulingDelayHeartbeat.IsLate(TimeSpan.FromMilliseconds(1500), interval, threshold));
        Assert.True(SchedulingDelayHeartbeat.IsLate(TimeSpan.FromSeconds(6), interval, threshold)); // a host pause
    }
}
