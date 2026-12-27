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
public interface ITenantMetadataCache
{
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
