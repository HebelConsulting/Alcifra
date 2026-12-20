using Alcifra.Infrastructure.Persistence;
using Npgsql;

namespace Alcifra.Api.Startup;

/// <summary>
/// Opens the configured standing pool (<c>Database:WarmPoolSize</c>, clamped to the pool ceiling) once at startup,
/// so a load burst does not meet the database by opening physical connections — DNS, TCP, TLS and authentication —
/// while it is already busy (#2815, 2026-12-20 morning analysis).
/// </summary>
/// <remarks>
/// The kiosk host is itself a container on a shared virtualisation node whose stalls hit name lookups and new
/// connections (ADR 0956); keeping the standing connections established from boot avoids adding new-connection
/// work to the first second of a burst. Off (0) unless a deployment asks; the warm count is also set as the
/// connection string's <c>Minimum Pool Size</c> by <see cref="DatabasePoolCeiling.Apply"/> so the pool's pruner
/// keeps them. A failed warm-up is a warning, never a startup failure: the pool still fills on demand.
/// </remarks>
public sealed class DatabasePoolWarmup(
    NpgsqlDataSource dataSource,
    IConfiguration configuration,
    DatabasePoolInfo pool,
    ILogger<DatabasePoolWarmup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var warm = Math.Clamp(configuration.GetValue<int?>("Database:WarmPoolSize") ?? 0, 0, pool.MaxPoolSize);
        if (warm == 0)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await Task.WhenAll(Enumerable.Range(0, warm).Select(async _ =>
            {
                await using var connection = await dataSource.OpenConnectionAsync(timeout.Token);
            }));
            logger.LogInformation(
                "Database connection pool warmed with {WarmPoolSize} standing connections (ceiling {MaxPoolSize} per replica)",
                warm, pool.MaxPoolSize);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "Database connection pool warm-up could not open {WarmPoolSize} standing connections; the pool fills on demand",
                warm);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
