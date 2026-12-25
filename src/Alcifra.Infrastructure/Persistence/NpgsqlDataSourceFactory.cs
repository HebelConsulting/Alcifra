using Npgsql;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Builds the process's pooled Npgsql data sources (primary, and the optional read replica) with the rotating
/// credential provider when one is active (#1274, ADR 1260). Kept in one place so the primary and replica
/// pools cannot drift in how they present the credential.
/// </summary>
public static class NpgsqlDataSourceFactory
{
    public static NpgsqlDataSource Build(string connectionString, RefreshableDatabasePassword password)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);

        if (password.IsActive)
        {
            // PER CONNECTION, not periodic. A timer does not run while the host is suspended, so a rotation
            // during a sleep left Npgsql holding a dead password and every connection failing 28P01 until a
            // restart (#1274). Asked per connection, the password can be re-read the moment the database
            // says it is wrong.
            //
            // The cost this would otherwise carry is why RefreshableDatabasePassword exists: a naive
            // per-connection provider calls the secrets store on every physical connection open, turning an
            // OpenBao blip into an app outage. Behind the cache this is a memory read in the steady state.
            builder.UsePasswordProvider(
                _ => password.GetAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult(),
                (_, cancellationToken) => password.GetAsync(cancellationToken));
        }

        return builder.Build();
    }
}
