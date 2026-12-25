using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Probes the read replica's replay position against the primary's current WAL position (ADR 1260). While the
/// replayed position is behind the primary by more than <see cref="DatabaseReplicaOptions.LagThreshold"/>, the
/// monitor marks the replica unhealthy and GET reads fall back to the primary automatically; once it catches up
/// they resume on the replica.
/// </summary>
/// <remarks>
/// The check compares the replica's replayed LSN with the primary's current LSN first, so a caught-up replica on
/// an idle primary measures zero lag rather than the age of its last transaction. Only while the LSNs differ is
/// the replica's `now() - pg_last_xact_replay_timestamp()` used as the lag estimate. An unknown position or a
/// failed probe is treated as unhealthy (fail-safe to the primary), and state carries the last measurement only
/// for a bounded age so a stopped monitor cannot keep a replica "healthy" forever.
/// </remarks>
public sealed class ReadReplicaMonitor(
    DatabaseDataSources dataSources,
    ReadReplicaMonitorState state,
    DatabaseReplicaOptions options,
    TimeProvider time,
    ILogger<ReadReplicaMonitor> logger) : BackgroundService
{
    private bool? _lastHealthy;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!dataSources.HasReplica)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.ProbeInterval);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ProbeOnceAsync(stoppingToken);
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProbeOnceAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        try
        {
            var primaryLsn = await ReadPrimaryLsnAsync(cancellationToken);
            var (replayLsn, replayAge) = await ReadReplicaPositionAsync(cancellationToken);

            if (primaryLsn is null || replayLsn is null)
            {
                Unhealthy(now, "the primary or replica reported no WAL position");
                return;
            }

            TimeSpan lag;
            if (string.Equals(primaryLsn, replayLsn, StringComparison.OrdinalIgnoreCase))
            {
                lag = TimeSpan.Zero;
            }
            else if (replayAge is { } age)
            {
                lag = age < TimeSpan.Zero ? TimeSpan.Zero : age;
            }
            else
            {
                Unhealthy(now, "the replica has not replayed a transaction yet");
                return;
            }

            state.RecordMeasurement(lag, options.LagThreshold, now);
            var healthy = lag <= options.LagThreshold;
            if (_lastHealthy != healthy)
            {
                if (healthy)
                {
                    logger.LogInformation(
                        "Read replica is healthy again (replay lag {LagMs} ms, threshold {ThresholdMs} ms); eligible reads resume on it",
                        (long)lag.TotalMilliseconds,
                        (long)options.LagThreshold.TotalMilliseconds);
                }
                else
                {
                    logger.LogWarning(
                        "Read replica replay lag is {LagMs} ms, above the {ThresholdMs} ms threshold; eligible reads fall back to the primary until it catches up",
                        (long)lag.TotalMilliseconds,
                        (long)options.LagThreshold.TotalMilliseconds);
                }

                _lastHealthy = healthy;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Unhealthy(now, e.Message, e);
        }
    }

    private void Unhealthy(DateTimeOffset now, string why, Exception? exception = null)
    {
        state.RecordFailure(now);
        if (_lastHealthy != false)
        {
            if (exception is null)
            {
                logger.LogWarning("Read replica is not usable ({Why}); eligible reads fall back to the primary", why);
            }
            else
            {
                logger.LogWarning(exception, "Read replica probe failed ({Why}); eligible reads fall back to the primary", why);
            }

            _lastHealthy = false;
        }
    }

    private async Task<string?> ReadPrimaryLsnAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSources.Primary.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT pg_current_wal_lsn()::text", connection);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private async Task<(string? Lsn, TimeSpan? Age)> ReadReplicaPositionAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSources.Replica!.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_last_wal_replay_lsn()::text,
                   CASE WHEN pg_last_xact_replay_timestamp() IS NULL THEN NULL
                        ELSE EXTRACT(EPOCH FROM (now() - pg_last_xact_replay_timestamp()))::double precision
                   END
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (null, null);
        }

        var lsn = reader.IsDBNull(0) ? null : reader.GetString(0);
        var age = reader.IsDBNull(1) ? (TimeSpan?)null : TimeSpan.FromSeconds(reader.GetDouble(1));
        return (lsn, age);
    }
}
