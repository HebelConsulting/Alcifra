using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Caching;

/// <summary>
/// Writes the metadata cache's per-kind counters as a periodic Information summary (2026-12-28 benchmark
/// measures), so a night's log says which kinds hit L1, hit Valkey or fell through to the database without an
/// operator asking. Counters are deltas since the previous tick; a quiet interval logs nothing.
/// </summary>
public sealed class MetadataCacheStatsReporter(
    TenantMetadataCache cache,
    IConfiguration configuration,
    ILogger<MetadataCacheStatsReporter> logger) : BackgroundService
{
    public const int DefaultIntervalMs = 60_000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalMs = configuration.GetValue<int?>("Diagnostics:MetadataCacheStatsIntervalMs") ?? DefaultIntervalMs;
        if (intervalMs <= 0)
        {
            return; // explicitly switched off (0)
        }

        var previous = cache.GetSnapshot();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var snapshot = cache.GetSnapshot();
                var delta = snapshot.Since(previous);
                previous = snapshot;
                foreach (var kind in delta.Kinds)
                {
                    if (kind.Requests == 0)
                    {
                        continue;
                    }

                    var answeredByCache = kind.L1Hits + kind.L2Hits;
                    var hitPercent = Math.Round(100.0 * answeredByCache / kind.Requests, 1);
                    logger.LogInformation(
                        "Metadata cache stats: kind {Kind} requests {Requests} L1Hits {L1Hits} L2Hits {L2Hits} L2Misses {L2Misses} bypasses {Bypasses} dbLoads {DatabaseLoads} hitPercent {HitPercent}",
                        kind.Kind,
                        kind.Requests,
                        kind.L1Hits,
                        kind.L2Hits,
                        kind.L2Misses,
                        kind.Bypasses,
                        kind.DatabaseLoads,
                        hitPercent);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
