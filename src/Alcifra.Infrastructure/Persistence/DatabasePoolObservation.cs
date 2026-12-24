namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// What this process's EF connection use looked like at one sampling instant, plus the peaks seen since the
/// previous sample (#3003, 2026-12-24 analysis).
/// </summary>
/// <param name="Busy">EF connections currently open (checked out of Npgsql's pool).</param>
/// <param name="BusyMax">Most simultaneously open since the previous snapshot.</param>
/// <param name="Waiting">Connection opens in flight right now (waiting for a free pooled connection, or a new one being established).</param>
/// <param name="WaitingMax">Most simultaneous opens since the previous snapshot — a burst can wait between two samples.</param>
/// <param name="MaxOpenMs">Slowest connection open since the previous snapshot, in milliseconds.</param>
public sealed record DatabasePoolSnapshot(int Busy, int BusyMax, int Waiting, int WaitingMax, double MaxOpenMs);

/// <summary>
/// Counts this process's EF connections in use and in the middle of opening, so a sampler can report the
/// per-instance pool pressure the Npgsql driver does not expose publicly (#3003).
/// </summary>
/// <remarks>
/// Fed by <see cref="DatabaseConnectionTimingInterceptor"/>, which sees every EF connection open and close.
/// The counts are this process's; the physical connections Postgres reports for the same client address also
/// include transient unpooled connections (the readiness probe), which is why the sampler reports the total
/// from the database and the checked-out and waiting counts from here.
/// </remarks>
public sealed class DatabasePoolObservation
{
    private readonly Lock _gate = new();
    private int _busy;
    private int _busyMax;
    private int _opening;
    private int _openingMax;
    private long _maxOpenTicks;

    /// <summary>An EF connection open is about to start — possibly waiting for a pooled connection.</summary>
    public void OpenStarted()
    {
        lock (_gate)
        {
            _opening++;
            if (_opening > _openingMax)
            {
                _openingMax = _opening;
            }
        }
    }

    /// <summary>An open completed: the pooled connection is now checked out.</summary>
    public void Opened(TimeSpan elapsed)
    {
        lock (_gate)
        {
            _opening--;
            _busy++;
            if (_busy > _busyMax)
            {
                _busyMax = _busy;
            }

            RecordOpen(elapsed);
        }
    }

    /// <summary>An open failed or was cancelled: nothing is checked out, and the wait is still worth knowing.</summary>
    public void OpenFailed(TimeSpan elapsed)
    {
        lock (_gate)
        {
            _opening--;
            RecordOpen(elapsed);
        }
    }

    /// <summary>An EF connection closed: the pooled connection is returned.</summary>
    public void Closed()
    {
        lock (_gate)
        {
            _busy--;
        }
    }

    /// <summary>Reads the current counts and resets the peaks, so each sample describes its own interval.</summary>
    /// <remarks>
    /// Each peak restarts at the CURRENT count, not at zero: the interval begins at the snapshot instant, so a
    /// pool that holds twenty busy connections throughout the next interval must still report a maximum of
    /// twenty even if no connection opens or closes in between.
    /// </remarks>
    public DatabasePoolSnapshot TakeSnapshot()
    {
        lock (_gate)
        {
            var snapshot = new DatabasePoolSnapshot(
                _busy,
                Math.Max(_busy, _busyMax),
                _opening,
                Math.Max(_opening, _openingMax),
                TimeSpan.FromTicks(_maxOpenTicks).TotalMilliseconds);
            _busyMax = _busy;
            _openingMax = _opening;
            _maxOpenTicks = 0;
            return snapshot;
        }
    }

    private void RecordOpen(TimeSpan elapsed)
    {
        if (elapsed.Ticks > _maxOpenTicks)
        {
            _maxOpenTicks = elapsed.Ticks;
        }
    }
}
