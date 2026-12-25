namespace Alcifra.Infrastructure.Persistence;

/// <summary>What the monitor last measured, for the request path and the diagnostic pool sample.</summary>
public sealed record ReadReplicaMonitorSnapshot(
    bool Healthy,
    TimeSpan? Lag,
    DateTimeOffset? MeasuredAt,
    int Fallbacks);

/// <summary>
/// The process-wide state of the read replica (ADR 1260): the latest replay lag, whether it is usable, and how
/// many otherwise-eligible reads were sent to the primary because it was not. Written by the monitor, read by
/// the route middleware and the pool sampler; every member is thread-safe.
/// </summary>
public sealed class ReadReplicaMonitorState
{
    private readonly object _gate = new();
    private bool _healthy;
    private TimeSpan? _lag;
    private DateTimeOffset? _measuredAt;
    private int _fallbacks;

    /// <summary>Records a measurement and whether it is within the configured lag threshold.</summary>
    public void RecordMeasurement(TimeSpan lag, TimeSpan threshold, DateTimeOffset now)
    {
        lock (_gate)
        {
            _lag = lag;
            _measuredAt = now;
            _healthy = lag <= threshold;
        }
    }

    /// <summary>Records a failed or unusable probe; reads fall back until a later probe succeeds.</summary>
    public void RecordFailure(DateTimeOffset now)
    {
        lock (_gate)
        {
            _healthy = false;
            _lag = null;
            _measuredAt = now;
        }
    }

    /// <summary>Counts one otherwise-eligible read that fell back to the primary.</summary>
    public void IncrementFallback() => Interlocked.Increment(ref _fallbacks);

    /// <summary>
    /// Whether the replica is healthy AND the last measurement is fresh enough to trust. A lagging or stopped
    /// monitor therefore falls back to the primary rather than serving stale evidence forever.
    /// </summary>
    public bool IsHealthy(DateTimeOffset now, TimeSpan maxAge)
    {
        lock (_gate)
        {
            return _healthy && _measuredAt is { } measured && now - measured <= maxAge;
        }
    }

    public ReadReplicaMonitorSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new(_healthy, _lag, _measuredAt, Volatile.Read(ref _fallbacks));
        }
    }
}
