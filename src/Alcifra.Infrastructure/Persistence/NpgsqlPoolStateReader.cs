using Microsoft.Extensions.Logging;
using Npgsql;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>How many physical database connections this instance's address holds, and how many are executing a query.</summary>
public sealed record PostgresPoolState(int Total, int Active);

/// <summary>
/// Reads THIS instance's share of <c>pg_stat_activity</c> through its own unpooled connection (#3003,
/// 2026-12-24 analysis): the physical connections Postgres holds for this process's client address, and how
/// many are active.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its own data source, with pooling OFF</b>, for the same reason the readiness probe has one (ADR 0807):
/// asking the app's own pool would compete for the very connection slot under investigation, and during a
/// saturated pool the sample would wait for the slot too. At most one transient connection exists per sample,
/// and it is excluded from its own count by <c>pg_backend_pid()</c>.
/// </para>
/// <para>
/// <b>Scoped by client address.</b> <c>client_addr = inet_client_addr()</c> selects the connections arriving
/// from this instance's own network address — the two kiosk instances have distinct container addresses, so
/// each reads only its own pool. That is the attribution the per-instance pool question needs; on a
/// deployment where two instances share one source address the sample is their combined count.
/// </para>
/// <para>
/// A sample that cannot be taken returns <c>null</c> and is logged at Debug: the readiness probe and the slow
/// connection-open warnings already raise the database's own failures.
/// </para>
/// </remarks>
public sealed class NpgsqlPoolStateReader : IAsyncDisposable
{
    private const int TimeoutSeconds = 2;

    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger _logger;

    public NpgsqlPoolStateReader(
        string connectionString, RefreshableDatabasePassword password, ILogger logger)
    {
        _logger = logger;

        var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            Timeout = TimeoutSeconds,
        }.ConnectionString);

        if (password.IsActive)
        {
            builder.UsePasswordProvider(
                _ => password.GetAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult(),
                (_, cancellationToken) => password.GetAsync(cancellationToken));
        }

        _dataSource = builder.Build();
    }

    public async Task<PostgresPoolState?> TryReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = TimeoutSeconds;
            command.CommandText = """
                SELECT count(*)::int,
                       count(*) FILTER (WHERE state = 'active')::int
                FROM pg_stat_activity
                WHERE client_addr = inet_client_addr()
                  AND pid <> pg_backend_pid()
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new PostgresPoolState(reader.GetInt32(0), reader.GetInt32(1))
                : null;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or IOException or InvalidOperationException)
        {
            _logger.LogDebug(e, "Database pool state sample could not be taken.");
            return null;
        }
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
