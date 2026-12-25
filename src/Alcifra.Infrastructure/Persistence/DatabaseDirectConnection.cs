using Npgsql;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// An unpooled connection to the database's direct endpoint (not through PgBouncer), for the few operations that
/// need session semantics across statements (ADR 1260, Tranche 1): the startup seed lock holds a session-level
/// advisory lock on one connection, which transaction pooling cannot keep.
/// </summary>
/// <remarks>
/// <para>
/// Configured by <c>ConnectionStrings:Direct</c> (the runtime role's direct Postgres address). When it is unset —
/// every small or development deployment, which talks to Postgres directly — <see cref="IsConfigured"/> is false
/// and callers keep their existing connection (the app's own, or the DbContext's).
/// </para>
/// <para>
/// <b>Unpooled on purpose.</b> The direct connection exists to hold a session lock on ONE physical connection and
/// to disappear when the holder finishes; a pool would keep a released advisory lock alive on an idle connection
/// and reuse it unexpectedly. The rotating OpenBao runtime credential is presented through the same
/// <see cref="RefreshableDatabasePassword"/> provider the app's own pool uses, so a rotation is picked up on the
/// next direct open.
/// </para>
/// </remarks>
public sealed class DatabaseDirectConnection : IAsyncDisposable
{
    private readonly NpgsqlDataSource? _dataSource;

    public DatabaseDirectConnection(string? connectionString, RefreshableDatabasePassword password)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
        }.ConnectionString);

        if (password.IsActive)
        {
            builder.UsePasswordProvider(
                _ => password.GetAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult(),
                (_, cancellationToken) => password.GetAsync(cancellationToken));
        }

        _dataSource = builder.Build();
    }

    /// <summary>Whether a direct endpoint is configured (false: the caller uses its existing connection).</summary>
    public bool IsConfigured => _dataSource is not null;

    /// <summary>Opens a new physical connection to the direct endpoint.</summary>
    public async ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            throw new InvalidOperationException("No direct database connection is configured (ConnectionStrings:Direct).");
        }

        return await _dataSource.OpenConnectionAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => _dataSource?.DisposeAsync() ?? ValueTask.CompletedTask;
}
