using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Startup;

/// <summary>
/// Periodically logs one line about this instance's database pool, so the benchmark analysis can tell whether a
/// burst of connections is one instance's pool saturating or the shared ceiling (#3003, 2026-12-24 analysis).
/// </summary>
/// <remarks>
/// <para>
/// The line carries: <c>Total</c> — the physical connections Postgres holds for this instance's client address;
/// <c>Busy</c> — EF connections checked out in this process; <c>Idle</c> — the rest of Total, i.e. held by the
/// pool without being used; <c>Waiting</c> — connection opens in flight at the sample instant; and the interval
/// peaks <c>BusyMax</c>, <c>WaitingMax</c> and <c>MaxOpenMs</c>, so a wait that begins and ends between two
/// samples is still recorded. <c>PgActive</c> is the part of Total Postgres is executing a query on right now.
/// </para>
/// <para>
/// Every <c>Diagnostics:DatabasePoolSampleIntervalMs</c> (default 5000); a non-positive or missing value uses
/// the default. The state comes from <see cref="NpgsqlPoolStateReader"/> through its own unpooled connection,
/// which is why a sample still arrives while the pool is saturated.
/// </para>
/// </remarks>
public sealed class DatabasePoolSampler(
    NpgsqlPoolStateReader state,
    DatabasePoolObservation observation,
    DatabasePoolInfo pool,
    ReadReplicaMonitorState replicaState,
    IConfiguration configuration,
    ILogger<DatabasePoolSampler> logger) : BackgroundService
{
    public const int DefaultIntervalMs = 5000;

    public static TimeSpan IntervalFrom(IConfiguration configuration) =>
        TimeSpan.FromMilliseconds(
            configuration.GetValue<int?>("Diagnostics:DatabasePoolSampleIntervalMs") is { } ms && ms > 0
                ? ms
                : DefaultIntervalMs);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(IntervalFrom(configuration));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var snapshot = observation.TakeSnapshot();
                var postgres = await state.TryReadAsync(stoppingToken);
                if (postgres is null)
                {
                    continue;
                }

                var replica = replicaState.Snapshot();
                var idle = Math.Max(0, postgres.Total - snapshot.Busy);
                logger.LogInformation(
                    "Database pool sample: total {Total} idle {Idle} busy {Busy} busyMax {BusyMax} waiting {Waiting} waitingMax {WaitingMax} maxOpenMs {MaxOpenMs} pgActive {PgActive} ceiling {MaxPoolSize} replicaHealthy {ReplicaHealthy} replicaLagMs {ReplicaLagMs} replicaFallbacks {ReplicaFallbacks}",
                    postgres.Total,
                    idle,
                    snapshot.Busy,
                    snapshot.BusyMax,
                    snapshot.Waiting,
                    snapshot.WaitingMax,
                    (long)Math.Round(snapshot.MaxOpenMs),
                    postgres.Active,
                    pool.MaxPoolSize,
                    replica.Healthy,
                    replica.Lag is { } lag ? (long)Math.Round(lag.TotalMilliseconds) : -1,
                    replica.Fallbacks);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
