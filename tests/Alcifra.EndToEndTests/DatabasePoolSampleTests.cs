using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// The per-instance database pool sample added for the benchmark's stall analysis (#3003, 2026-12-24): the
// reader's pg_stat_activity query must count the physical connections this process's pooled data source holds
// for its own client address. Only a real Postgres can answer whether client_addr = inet_client_addr()
// attributes the right connections, which is why this lives here and not in the unit suite.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class DatabasePoolSampleTests
{
    private readonly E2EApiFactory _factory;

    public DatabasePoolSampleTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task The_reader_counts_this_instances_physical_connections()
    {
        // Warm one pooled connection of the app's own data source: after the query it returns to Npgsql's pool
        // and its physical connection stays open, so Postgres still lists it for this client address.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            _ = await db.Tenants.CountAsync();
        }

        var reader = _factory.Services.GetRequiredService<NpgsqlPoolStateReader>();
        var state = await reader.TryReadAsync(CancellationToken.None);

        Assert.NotNull(state);
        Assert.True(state!.Total >= 1, $"expected the pooled physical connection to be counted, got {state}");
        Assert.InRange(state.Active, 0, state.Total);
    }
}
