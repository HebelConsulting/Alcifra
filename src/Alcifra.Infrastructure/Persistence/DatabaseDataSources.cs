using Npgsql;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// The process's database data sources (ADR 1260, Tranche 1): the primary pool every write and non-eligible read
/// uses, and the optional read-replica pool. Both are registered once, so the connection budget stays explicit.
/// </summary>
public sealed class DatabaseDataSources(NpgsqlDataSource primary, NpgsqlDataSource? replica) : IDisposable, IAsyncDisposable
{
    public NpgsqlDataSource Primary { get; } = primary;

    /// <summary>The replica pool, or <c>null</c> when <c>ConnectionStrings:ReadReplica</c> is unset.</summary>
    public NpgsqlDataSource? Replica { get; } = replica;

    public bool HasReplica => Replica is not null;

    public void Dispose()
    {
        Primary.Dispose();
        Replica?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Primary.DisposeAsync();
        if (Replica is not null)
        {
            await Replica.DisposeAsync();
        }
    }
}
