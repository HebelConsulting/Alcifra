using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Builds an <see cref="AlcifraDbContext"/> bound to the PRIMARY data source regardless of the request's route
/// (ADR 1260). OpenIddict's token and authorization entry validation resolves this through
/// <c>PrimaryOpenIddictContext</c>, because a revoked token must never be judged against a lagging replica; the
/// request's own context is then free to read from the replica for an eligible GET.
/// </summary>
public sealed class PrimaryDbContextFactory(IServiceProvider services, DatabaseDataSources dataSources)
{
    public AlcifraDbContext Create()
    {
        var builder = new DbContextOptionsBuilder<AlcifraDbContext>();
        DatabaseDbContextOptions.Configure(services, builder, dataSources.Primary);
        return ActivatorUtilities.CreateInstance<AlcifraDbContext>(services, builder.Options);
    }
}
