namespace Alcifra.Application.Abstractions;

/// <summary>
/// A versioned per-tenant cache of tenant-wide metadata (ADR 1273, building on ADR 1247's request-scoped memo).
/// </summary>
/// <remarks>
/// <para>
/// The cache is <b>fail-closed</b>: when its version cannot be confirmed — not configured, Valkey unreachable,
/// the invalidation subscriber not connected — <see cref="GetOrLoadAsync{T}"/> calls the loader and returns
/// that, i.e. the request behaves exactly as it did before the cache existed. A stale containment rule is
/// permissive (ADR 0655), so the cache never answers when its version is unknown.
/// </para>
/// <para>
/// Every entry is keyed by the tenant's current epoch and version. <see cref="InvalidateAsync"/> advances the
/// version, so every entry written before a metadata change becomes unreachable at once.
/// </para>
/// </remarks>
/// <summary>What one metadata <c>kind</c> asked of the cache since the process started (2026-12-28 benchmark measures).</summary>
/// <remarks>
/// <para><see cref="Requests"/> is every <see cref="ITenantMetadataCache.GetOrLoadAsync{T}"/> call for this kind.
/// <see cref="L1Hits"/> and <see cref="L2Hits"/> were answered without touching the database; every remaining
/// request ran the loader (<see cref="DatabaseLoads"/>), which <see cref="L2Misses"/> explains when the store
/// answered without a usable entry and <see cref="Bypasses"/> explains when the cache was skipped entirely
/// (not configured, unavailable or an unconfirmed version — fail-closed).</para>
/// <para>Read <see cref="Requests"/> as the total; a snapshot taken mid-request can briefly differ by one in
/// flight from the sum of the outcomes.</para>
/// </remarks>
public sealed record MetadataCacheKindStats(
    string Kind,
    long Requests,
    long L1Hits,
    long L2Hits,
    long L2Misses,
    long Bypasses,
    long DatabaseLoads);

/// <summary>A point-in-time reading of the metadata cache's per-kind counters.</summary>
public sealed record MetadataCacheSnapshot(DateTimeOffset CapturedAt, IReadOnlyList<MetadataCacheKindStats> Kinds)
{
    /// <summary>The difference between two readings, kind by kind (kinds absent earlier count from zero).</summary>
    public MetadataCacheSnapshot Since(MetadataCacheSnapshot earlier)
    {
        var before = earlier.Kinds.ToDictionary(k => k.Kind, StringComparer.Ordinal);
        return new MetadataCacheSnapshot(CapturedAt, [.. Kinds.Select(k =>
        {
            before.TryGetValue(k.Kind, out var prior);
            return new MetadataCacheKindStats(
                k.Kind,
                k.Requests - (prior?.Requests ?? 0),
                k.L1Hits - (prior?.L1Hits ?? 0),
                k.L2Hits - (prior?.L2Hits ?? 0),
                k.L2Misses - (prior?.L2Misses ?? 0),
                k.Bypasses - (prior?.Bypasses ?? 0),
                k.DatabaseLoads - (prior?.DatabaseLoads ?? 0));
        })]);
    }
}

public interface ITenantMetadataCache
{
    /// <summary>The per-kind counters since the process started.</summary>
    MetadataCacheSnapshot GetSnapshot();

    /// <summary>
    /// Returns the cached value for <paramref name="key"/> under the tenant's current epoch/version, calling
    /// <paramref name="load"/> on a miss. A null loaded value is returned but not stored.
    /// </summary>
    Task<T?> GetOrLoadAsync<T>(
        Guid tenantId,
        string kind,
        string key,
        Func<CancellationToken, Task<T?>> load,
        CancellationToken cancellationToken = default)
        where T : class;

    /// <summary>
    /// Advances the version of each named tenant's metadata so every entry written before is unreachable.
    /// Best-effort by contract: this must never throw and never fail a committed save (the implementation logs
    /// and the local entries fall out at their TTL); callers invoke it after the write committed.
    /// </summary>
    Task InvalidateAsync(IReadOnlyCollection<Guid> tenantIds, CancellationToken cancellationToken = default);
}
