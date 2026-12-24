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
public sealed class DatabaseConnectionTimingInterceptor(DatabaseTimingOptions options, ILogger logger) : DbConnectionInterceptor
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
        Observe(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Observe(connection);
        return base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData)
    {
        Observe(connection);
        base.ConnectionFailed(connection, eventData);
    }

    public override Task ConnectionFailedAsync(
        DbConnection connection, ConnectionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Observe(connection);
        return base.ConnectionFailedAsync(connection, eventData, cancellationToken);
    }

    private void Begin(DbConnection connection)
    {
        _starts.Remove(connection);
        _starts.Add(connection, new StrongBox<long>(Stopwatch.GetTimestamp()));
    }

    private void Observe(DbConnection connection)
    {
        if (!_starts.TryGetValue(connection, out var started))
        {
            return;
        }

        _starts.Remove(connection);
        var elapsed = Stopwatch.GetElapsedTime(started.Value);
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
