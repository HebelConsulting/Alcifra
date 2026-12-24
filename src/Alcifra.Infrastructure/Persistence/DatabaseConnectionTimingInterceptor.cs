using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Times every EF Core connection open — including the wait for a free pooled connection — and logs a slow open
/// at Warning (#2853). A slow endpoint with a slow open but no slow command is pool wait; one with a slow
/// command is execution. The connection string is never logged.
/// </summary>
/// <remarks>
/// Each open and close is also reported to <see cref="DatabasePoolObservation"/>, so a periodic sampler can
/// report this instance's busy, idle and waiting connections (#3003, 2026-12-24 analysis).
/// </remarks>
public sealed class DatabaseConnectionTimingInterceptor(
    DatabaseTimingOptions options, ILogger logger, DatabasePoolObservation observation) : DbConnectionInterceptor
{
    private readonly ConditionalWeakTable<DbConnection, StrongBox<long>> _starts = [];

    public override InterceptionResult ConnectionOpening(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        Begin(connection);
        return base.ConnectionOpening(connection, eventData, result);
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        Begin(connection);
        return base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        Observe(connection, opened: true);
        base.ConnectionOpened(connection, eventData);
    }

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Observe(connection, opened: true);
        return base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData)
    {
        Observe(connection, opened: false);
        base.ConnectionFailed(connection, eventData);
    }

    public override Task ConnectionFailedAsync(
        DbConnection connection, ConnectionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Observe(connection, opened: false);
        return base.ConnectionFailedAsync(connection, eventData, cancellationToken);
    }

    public override void ConnectionClosed(DbConnection connection, ConnectionEndEventData eventData)
    {
        observation.Closed();
        base.ConnectionClosed(connection, eventData);
    }

    public override Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData)
    {
        observation.Closed();
        return base.ConnectionClosedAsync(connection, eventData);
    }

    private void Begin(DbConnection connection)
    {
        // A connection already being tracked keeps its open count: an open watched twice is one open.
        if (!_starts.TryGetValue(connection, out _))
        {
            observation.OpenStarted();
        }

        _starts.Remove(connection);
        _starts.Add(connection, new StrongBox<long>(Stopwatch.GetTimestamp()));
    }

    private void Observe(DbConnection connection, bool opened)
    {
        if (!_starts.TryGetValue(connection, out var started))
        {
            return;
        }

        _starts.Remove(connection);
        var elapsed = Stopwatch.GetElapsedTime(started.Value);
        if (opened)
        {
            observation.Opened(elapsed);
        }
        else
        {
            observation.OpenFailed(elapsed);
        }

        var trace = Alcifra.Application.Abstractions.RequestPhaseTrace.Current;
        trace?.AddDbConnection(elapsed);
        if (elapsed >= options.SlowConnectionOpenWarning)
        {
            logger.LogWarning(
                "Database connection open took {ElapsedMs} ms (warning from {WarnMs} ms; request {RequestCorrelationId}); on a pooled data source this includes the wait for a free connection.",
                (long)elapsed.TotalMilliseconds,
                (long)options.SlowConnectionOpenWarning.TotalMilliseconds,
                trace?.CorrelationId ?? "none");
            return;
        }

        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace("Database connection open took {ElapsedMs} ms.", elapsed.TotalMilliseconds);
        }
    }
}
