using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Configures <see cref="AlcifraDbContext"/> options identically whether the context is the request's routed
/// one or the primary-only authentication context (ADR 1260): the chosen data source, the timing interceptors
/// the benchmark reads, and the credential-refresh interceptor.
/// </summary>
public static class DatabaseDbContextOptions
{
    public static void Configure(
        IServiceProvider services, DbContextOptionsBuilder options, NpgsqlDataSource dataSource)
    {
        options.UseNpgsql(dataSource);

        var loggers = services.GetRequiredService<ILoggerFactory>();
        var timing = services.GetRequiredService<DatabaseTimingOptions>();
        options.AddInterceptors(
            new DatabaseConnectionTimingInterceptor(
                timing,
                loggers.CreateLogger<DatabaseConnectionTimingInterceptor>(),
                services.GetRequiredService<DatabasePoolObservation>()),
            new DatabaseCommandTimingInterceptor(
                timing, loggers.CreateLogger<DatabaseCommandTimingInterceptor>()),
            // Flushes a transactional metadata write's cache invalidation at commit, never before (ADR 1273).
            new MetadataInvalidationInterceptor(
                services.GetRequiredService<MetadataInvalidationQueue>(),
                services.GetRequiredService<Alcifra.Application.Abstractions.ITenantMetadataCache>()));

        // The database is the authority on whether the credential is current, and 28P01 is it saying so.
        if (services.GetRequiredService<RefreshableDatabasePassword>() is { IsActive: true } password)
        {
            options.AddInterceptors(new DatabaseCredentialInterceptor(password));
        }
    }
}
