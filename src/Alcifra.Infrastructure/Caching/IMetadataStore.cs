namespace Alcifra.Infrastructure.Caching;

/// <summary>The tenant's metadata epoch and version (ADR 1273): the pair every cache entry is keyed by.</summary>
public readonly record struct MetadataVersion(string Epoch, long Version);

/// <summary>
/// The low-level key/value and version operations the tenant metadata cache needs (ADR 1273). The Valkey
/// implementation is thin; tests supply an in-memory one so the cache's version, L1 and fail-closed logic runs
/// without a server.
/// </summary>
public interface IMetadataStore
{
    /// <summary>
    /// True only while the store is connected and its invalidation subscription is active. The cache is
    /// fail-closed: when this is false it loads from the database instead of serving cached metadata.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// The tenant's current epoch and version, creating both on first use (epoch random, version 0). An epoch
    /// that vanished — a flushed Valkey — becomes a NEW one, so no pre-loss entry can ever match again.
    /// </summary>
    Task<MetadataVersion> GetVersionAsync(Guid tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Advances the tenant's version and publishes the new pair on the invalidation channel. When the epoch
    /// was lost it creates a new epoch with version 1.
    /// </summary>
    Task<MetadataVersion> InvalidateAsync(Guid tenantId, CancellationToken cancellationToken);

    Task<string?> GetEntryAsync(
        Guid tenantId, MetadataVersion version, string kind, string key, CancellationToken cancellationToken);

    Task SetEntryAsync(
        Guid tenantId, MetadataVersion version, string kind, string key, string json, TimeSpan ttl,
        CancellationToken cancellationToken);

    /// <summary>
    /// Registers <paramref name="onInvalidated"/> for invalidation messages and marks the store available once
    /// subscribed. Returns once subscribed; the subscription stays for the store's lifetime.
    /// </summary>
    Task SubscribeInvalidationsAsync(Action<Guid, MetadataVersion> onInvalidated, CancellationToken cancellationToken);
}
