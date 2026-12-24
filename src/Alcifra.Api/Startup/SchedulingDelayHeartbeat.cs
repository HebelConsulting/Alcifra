using System.Diagnostics;

namespace Alcifra.Api.Startup;

/// <summary>
/// A once-a-second heartbeat measuring how late each tick arrived, so a host or process pause — the API process
/// not being scheduled while the requests it timed sit in the queue — is recorded in the instance's own log
/// even when no request happens to be in flight (#3003, 2026-12-24 analysis).
/// </summary>
/// <remarks>
/// <para>
/// The 2026-12-24 night showed both API instances going quiet for seconds while Postgres logged only fast
/// statements, and requests reporting <c>DbMs</c> far above what Postgres executed: evidence of the process
/// not running, invisible to a request-only trace. A heartbeat that is late by at least
/// <c>Diagnostics:SchedulingDelayWarningMs</c> (default 500 ms) says so at Warning with the delay, so the log
/// itself carries the pause's start and length. Thread-pool starvation and a stop-the-world GC pause delay the
/// same continuation; the analysis tells them apart from the request summaries' <c>ThreadPoolPendingMax</c> and
/// <c>GcPauseMs</c>.
/// </para>
/// <para>
/// Every <c>Diagnostics:HeartbeatIntervalMs</c> (default 1000); a non-positive or missing value uses the
/// default. Each tick's delay is measured from the previous tick's arrival, so the delay reported is what this
/// interval actually took beyond its expected length.
/// </para>
/// </remarks>
public sealed class SchedulingDelayHeartbeat(
    IConfiguration configuration,
    ILogger<SchedulingDelayHeartbeat> logger) : BackgroundService
{
    public const int DefaultIntervalMs = 1000;
    public const int DefaultWarningThresholdMs = 500;

    public static TimeSpan IntervalFrom(IConfiguration configuration) =>
        Milliseconds(configuration.GetValue<int?>("Diagnostics:HeartbeatIntervalMs"), DefaultIntervalMs);

    public static TimeSpan WarningThresholdFrom(IConfiguration configuration) =>
        Milliseconds(configuration.GetValue<int?>("Diagnostics:SchedulingDelayWarningMs"), DefaultWarningThresholdMs);

    /// <summary>Whether a tick that took <paramref name="observed"/> is late enough beyond its interval to report.</summary>
    public static bool IsLate(TimeSpan observed, TimeSpan interval, TimeSpan threshold) =>
        observed - interval >= threshold;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = IntervalFrom(configuration);
        var threshold = WarningThresholdFrom(configuration);
        var previous = Stopwatch.GetTimestamp();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(interval, stoppingToken);
                var now = Stopwatch.GetTimestamp();
                var observed = Stopwatch.GetElapsedTime(previous, now);
                previous = now;
                if (IsLate(observed, interval, threshold))
                {
                    logger.LogWarning(
                        "Process heartbeat arrived {LateMs} ms late (expected {IntervalMs} ms, observed {ObservedMs} ms): the process was not scheduled — a host pause, a GC pause or thread-pool starvation",
                        (long)(observed - interval).TotalMilliseconds,
                        (long)interval.TotalMilliseconds,
                        (long)observed.TotalMilliseconds);
                }
                else if (logger.IsEnabled(LogLevel.Trace))
                {
                    logger.LogTrace(
                        "Process heartbeat on time (expected {IntervalMs} ms, observed {ObservedMs} ms)",
                        (long)interval.TotalMilliseconds,
                        (long)observed.TotalMilliseconds);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private static TimeSpan Milliseconds(int? configured, int fallback) =>
        TimeSpan.FromMilliseconds(configured is { } ms && ms > 0 ? ms : fallback);
}
