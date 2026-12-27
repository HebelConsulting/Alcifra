using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Alcifra.Infrastructure.Caching;

/// <summary>
/// Subscribes this instance to the metadata invalidation channel (ADR 1273) and hands each message to
/// <see cref="TenantMetadataCache.OnInvalidated"/>. Until the subscription is active the store reports itself
/// unavailable, so the cache stays fail-closed and requests load metadata from the database.
/// </summary>
public sealed class MetadataCacheSubscriber : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    private readonly IMetadataStore? _store;
    private readonly TenantMetadataCache _cache;
    private readonly ILogger<MetadataCacheSubscriber> _logger;

    public MetadataCacheSubscriber(
        IMetadataStore? store,
        TenantMetadataCache cache,
        ILogger<MetadataCacheSubscriber> logger)
    {
        _store = store;
        _cache = cache;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_store is null)
        {
            // No Valkey configured: the cache is off (ADR 1273's fail-closed default) and there is nothing to
            // subscribe to.
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _store.SubscribeInvalidationsAsync(_cache.OnInvalidated, stoppingToken);
                // StackExchange.Redis keeps the subscription and re-subscribes it after a reconnect.
                return;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e,
                    "Metadata invalidation subscriber could not connect; the metadata cache stays fail-closed "
                    + "(database loads) until it does.");
                try
                {
                    await Task.Delay(RetryInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
