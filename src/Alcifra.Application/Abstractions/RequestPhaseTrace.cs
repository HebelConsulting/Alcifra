using System.Diagnostics;

namespace Alcifra.Application.Abstractions;

/// <summary>
/// Collects, for one HTTP request, the time it spent in the phases a benchmark investigation needs to tell
/// apart (#2916 T3): database commands and connection/pool opens, object-storage calls, and document finalize
/// stages (including the hash and the search-index enqueue).
/// </summary>
/// <remarks>
/// <para>
/// Ambient through an <see cref="AsyncLocal{T}"/> and created by the Api's request pipeline; outside a request
/// <see cref="Current"/> is null and every recorder method is a no-op, so background workers and tests pay
/// nothing. The request summary reads the accumulated numbers and emits them as structured properties beside
/// <c>Elapsed</c> and <c>SlowRequest</c>, so one line answers "was the time in Postgres, in the object store
/// or in finalize?" without joining several log events by hand.
/// </para>
/// <para>
/// All mutators are safe under the concurrent operations a request may fan out; totals are in ticks and read
/// back as milliseconds.
/// </para>
/// </remarks>
public sealed class RequestPhaseTrace
{
    private static readonly AsyncLocal<RequestPhaseTrace?> Ambient = new();

    private long _dbTicks;
    private int _dbCommands;
    private long _dbConnectionTicks;
    private int _dbConnections;
    private long _storageTicks;
    private int _storageCalls;
    private long _finalizeTicks;
    private int _finalizePasses;
    private long _finalizeHashTicks;
    private long _searchEnqueueTicks;
    private readonly long _gcPauseStartTicks = GC.GetTotalPauseDuration().Ticks;
    private long _threadPoolPendingMax = ThreadPool.PendingWorkItemCount;
    private readonly Lock _finalizeGate = new();
    private readonly List<string> _finalizeStages = [];

    /// <summary>The trace of the request being served, or null outside a request.</summary>
    public static RequestPhaseTrace? Current => Ambient.Value;

    /// <summary>The request's correlation id, so warnings emitted mid-request name it explicitly (#3003).</summary>
    public string? CorrelationId { get; private set; }

    /// <summary>Starts a request's trace, restoring whatever was current when the returned scope is disposed.</summary>
    public static Scope BeginScope(string? correlationId = null)
    {
        var previous = Ambient.Value;
        var trace = new RequestPhaseTrace { CorrelationId = correlationId };
        Ambient.Value = trace;
        return new Scope(trace, previous);
    }

    public void AddDbCommand(TimeSpan duration)
    {
        ObserveThreadPool();
        Interlocked.Add(ref _dbTicks, duration.Ticks);
        Interlocked.Increment(ref _dbCommands);
    }

    public void AddDbConnection(TimeSpan duration)
    {
        ObserveThreadPool();
        Interlocked.Add(ref _dbConnectionTicks, duration.Ticks);
        Interlocked.Increment(ref _dbConnections);
    }

    public void AddStorageCall(TimeSpan duration)
    {
        ObserveThreadPool();
        Interlocked.Add(ref _storageTicks, duration.Ticks);
        Interlocked.Increment(ref _storageCalls);
    }

    /// <summary>Records one document finalize pass and its last-seen stage summary.</summary>
    public void AddFinalize(TimeSpan total, IReadOnlyList<(string Name, TimeSpan Elapsed)> stages)
    {
        ObserveThreadPool();
        Interlocked.Add(ref _finalizeTicks, total.Ticks);
        Interlocked.Increment(ref _finalizePasses);
        foreach (var (name, elapsed) in stages)
        {
            switch (name)
            {
                case "hash":
                    Interlocked.Add(ref _finalizeHashTicks, elapsed.Ticks);
                    break;
                case "index-queue":
                    Interlocked.Add(ref _searchEnqueueTicks, elapsed.Ticks);
                    break;
            }
        }

        lock (_finalizeGate)
        {
            _finalizeStages.Add(string.Join(", ", stages.Select(s => $"{s.Name}={s.Elapsed.TotalMilliseconds:0}ms")));
        }
    }

    /// <summary>Starts timing one object-storage call against the current request's trace.</summary>
    public static Timing MeasureStorage() => new(Current);

    public double DbMs => TimeSpan.FromTicks(Interlocked.Read(ref _dbTicks)).TotalMilliseconds;

    public int DbCommands => Volatile.Read(ref _dbCommands);

    public double DbConnectionMs => TimeSpan.FromTicks(Interlocked.Read(ref _dbConnectionTicks)).TotalMilliseconds;

    public int DbConnections => Volatile.Read(ref _dbConnections);

    public double StorageMs => TimeSpan.FromTicks(Interlocked.Read(ref _storageTicks)).TotalMilliseconds;

    public int StorageCalls => Volatile.Read(ref _storageCalls);

    public double FinalizeMs => TimeSpan.FromTicks(Interlocked.Read(ref _finalizeTicks)).TotalMilliseconds;

    public int FinalizePasses => Volatile.Read(ref _finalizePasses);

    public double FinalizeHashMs => TimeSpan.FromTicks(Interlocked.Read(ref _finalizeHashTicks)).TotalMilliseconds;

    public double SearchEnqueueMs => TimeSpan.FromTicks(Interlocked.Read(ref _searchEnqueueTicks)).TotalMilliseconds;

    /// <summary>
    /// How much of this request's wall time the process spent in GC pauses (stop-the-world): a large value beside
    /// a small <see cref="DbMs"/> names a runtime pause as the cause of a slow request rather than the database.
    /// </summary>
    public double GcPauseMs => Math.Max(0, GC.GetTotalPauseDuration().Ticks - _gcPauseStartTicks) / (double)TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// The largest <see cref="ThreadPool.PendingWorkItemCount"/> seen while this request ran. A value above zero beside
    /// an inflated <see cref="DbMs"/> whose queries Postgres does not log as slow points at thread-pool queueing on
    /// the API side — the 2026-12-21 night's remaining hypothesis for the 3–7 s stalls at 60 users — rather than
    /// database execution, lock waits or GC (<see cref="GcPauseMs"/>).
    /// </summary>
    public long ThreadPoolPendingMax
    {
        get
        {
            ObserveThreadPool();
            return Volatile.Read(ref _threadPoolPendingMax);
        }
    }

    /// <summary>The thread pool's current thread count, read beside <see cref="ThreadPoolPendingMax"/>.</summary>
    public int ThreadPoolThreads => ThreadPool.ThreadCount;

    private void ObserveThreadPool()
    {
        var pending = ThreadPool.PendingWorkItemCount;
        var current = Volatile.Read(ref _threadPoolPendingMax);
        while (pending > current)
        {
            var seen = Interlocked.CompareExchange(ref _threadPoolPendingMax, pending, current);
            if (seen == current)
            {
                break;
            }

            current = seen;
        }
    }

    public IReadOnlyList<string> FinalizeStages
    {
        get
        {
            lock (_finalizeGate)
            {
                return [.. _finalizeStages];
            }
        }
    }

    /// <summary>Restores the enclosing ambient trace when the request ends.</summary>
    public sealed class Scope(RequestPhaseTrace trace, RequestPhaseTrace? previous) : IDisposable
    {
        public RequestPhaseTrace Trace { get; } = trace;

        public void Dispose() => Ambient.Value = previous;
    }

    /// <summary>A disposable stopwatch for one storage call; a no-op when no request trace is active.</summary>
    public readonly struct Timing : IDisposable
    {
        private readonly RequestPhaseTrace? _trace;
        private readonly long _started;

        internal Timing(RequestPhaseTrace? trace)
        {
            _trace = trace;
            _started = trace is null ? 0 : Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            if (_trace is not null)
            {
                _trace.AddStorageCall(Stopwatch.GetElapsedTime(_started));
            }
        }
    }
}
