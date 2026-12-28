using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Caching;

/// <summary>
/// The two-layer, versioned tenant metadata cache (ADR 1273): an in-process L1 with a hard 30 s TTL and a
/// Valkey L2 with a 10 min TTL, both keyed by the tenant's epoch and version so an invalidation makes every
/// older entry unreachable at once.
/// </summary>
/// <remarks>
/// <para>
/// <b>Fail-closed.</b> Every cache read first confirms the tenant's current epoch/version with the store. If
/// the store is not configured or unavailable, the version read fails times out, or a store operation throws,
/// the value is loaded from the database and returned uncached — never served from an entry whose version
/// could not be confirmed. A stale containment rule is permissive (ADR 0655).
/// </para>
/// <para>
/// <b>A load stores under the version it STARTED with</b>, captured before the loader ran. A write that bumps
/// the version while a load is in flight therefore leaves that value under the now-obsolete version, where no
/// later request can find it — a stale value can never be written under the new version.
/// </para>
/// </remarks>
public sealed class TenantMetadataCache : ITenantMetadataCache
{
    private static readonly TimeSpan L1Lifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan L2Lifetime = TimeSpan.FromMinutes(10);

    // A Valkey that takes longer than this is treated as unavailable for this lookup (fail-closed to the
    // database) rather than delaying the request indefinitely.
    private static readonly TimeSpan StoreTimeout = TimeSpan.FromMilliseconds(250);

    private const int MaxL1Entries = 2048;

    private readonly IMetadataStore? _store;
    private readonly ILogger<TenantMetadataCache> _logger;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<L1Key, L1Entry> _l1 = [];
    private readonly ConcurrentDictionary<string, KindCounters> _counters = new(StringComparer.Ordinal);

    public TenantMetadataCache(
        IMetadataStore? store,
        ILogger<TenantMetadataCache> logger,
        TimeProvider? clock = null)
    {
        _store = store;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<T?> GetOrLoadAsync<T>(
        Guid tenantId,
        string kind,
        string key,
        Func<CancellationToken, Task<T?>> load,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(load);
        var counters = CountersFor(kind);
        Interlocked.Increment(ref counters.Requests);

        if (_store is null || !_store.IsAvailable)
        {
            Interlocked.Increment(ref counters.Bypasses);
            Interlocked.Increment(ref counters.DatabaseLoads);
            return await load(cancellationToken);
        }

        MetadataVersion version;
        try
        {
            version = await _store.GetVersionAsync(tenantId, cancellationToken).WaitAsync(StoreTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e,
                "Metadata cache version unavailable for tenant {TenantId}; loading from the database.", tenantId);
            Interlocked.Increment(ref counters.Bypasses);
            Interlocked.Increment(ref counters.DatabaseLoads);
            return await load(cancellationToken);
        }

        if (TryGetL1<T>(tenantId, version, kind, key, out var cached))
        {
            Interlocked.Increment(ref counters.L1Hits);
            return cached;
        }

        string? fromStore;
        try
        {
            fromStore = await _store.GetEntryAsync(tenantId, version, kind, key, cancellationToken)
                .WaitAsync(StoreTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e,
                "Metadata cache read failed for tenant {TenantId} ({Kind}); loading from the database.", tenantId, kind);
            Interlocked.Increment(ref counters.Bypasses);
            Interlocked.Increment(ref counters.DatabaseLoads);
            return await load(cancellationToken);
        }

        if (fromStore is not null)
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(fromStore) is { } deserialized)
                {
                    StoreL1(tenantId, version, kind, key, deserialized);
                    Interlocked.Increment(ref counters.L2Hits);
                    return deserialized;
                }
            }
            catch (Exception e)
            {
                // An unreadable entry is a miss: the database is the source of truth.
                _logger.LogDebug(e,
                    "Metadata cache entry for tenant {TenantId} ({Kind}/{Key}) was unreadable; loading from the database.",
                    tenantId, kind, key);
            }
        }

        Interlocked.Increment(ref counters.L2Misses);
        Interlocked.Increment(ref counters.DatabaseLoads);
        var value = await load(cancellationToken);
        if (value is null)
        {
            return null;
        }

        string json;
        try
        {
            json = JsonSerializer.Serialize(value);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Metadata cache could not serialize {Type}; the loaded value is returned uncached.", typeof(T).Name);
            return value;
        }

        // L1 first, then L2 — the value is already in hand and a slow Valkey write must not fail the request.
        StoreL1(tenantId, version, kind, key, value);
        try
        {
            await _store.SetEntryAsync(tenantId, version, kind, key, json, L2Lifetime, cancellationToken)
                .WaitAsync(StoreTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e,
                "Metadata cache write failed for tenant {TenantId} ({Kind}); the loaded value is still returned.",
                tenantId, kind);
        }

        return value;
    }

    public MetadataCacheSnapshot GetSnapshot()
    {
        var kinds = _counters
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new MetadataCacheKindStats(
                pair.Key,
                Interlocked.Read(ref pair.Value.Requests),
                Interlocked.Read(ref pair.Value.L1Hits),
                Interlocked.Read(ref pair.Value.L2Hits),
                Interlocked.Read(ref pair.Value.L2Misses),
                Interlocked.Read(ref pair.Value.Bypasses),
                Interlocked.Read(ref pair.Value.DatabaseLoads)))
            .ToList();
        return new MetadataCacheSnapshot(_clock.GetUtcNow(), kinds);
    }

    private KindCounters CountersFor(string kind) => _counters.GetOrAdd(kind, static _ => new KindCounters());

    public async Task InvalidateAsync(IReadOnlyCollection<Guid> tenantIds, CancellationToken cancellationToken = default)
    {
        if (tenantIds.Count == 0)
        {
            return;
        }

        foreach (var tenantId in tenantIds)
        {
            PurgeTenant(tenantId);
        }

        if (_store is null)
        {
            return;
        }

        foreach (var tenantId in tenantIds)
        {
            try
            {
                // Not the caller's token: the bump must land even when the request that committed is already
                // being cancelled. The store timeout bounds the wait.
                var version = await _store.InvalidateAsync(tenantId, CancellationToken.None)
                    .WaitAsync(StoreTimeout, CancellationToken.None);
                OnInvalidated(tenantId, version);
            }
            catch (Exception e)
            {
                // Best-effort by contract (never fail a committed save). Local L1 entries were already purged;
                // other instances keep entries under the old version until their L1 TTL (≤ 30 s) or the next
                // confirmed version read, and the load path itself always confirms the version.
                _logger.LogWarning(e,
                    "Could not invalidate the metadata cache for tenant {TenantId}; cached entries fall out at their TTL.",
                    tenantId);
            }
        }
    }

    /// <summary>Ends the relevant L1 entries when an invalidation message arrives (own instance or a peer's).</summary>
    public void OnInvalidated(Guid tenantId, MetadataVersion version)
    {
        lock (_gate)
        {
            foreach (var key in _l1.Keys
                         .Where(k => k.TenantId == tenantId
                             && (k.Epoch != version.Epoch || k.Version < version.Version))
                         .ToList())
            {
                _l1.Remove(key);
            }
        }
    }

    private bool TryGetL1<T>(Guid tenantId, MetadataVersion version, string kind, string key, out T? value)
        where T : class
    {
        var l1Key = new L1Key(tenantId, version.Epoch, version.Version, kind, key, typeof(T));
        lock (_gate)
        {
            if (_l1.TryGetValue(l1Key, out var entry))
            {
                if (entry.ExpiresAt > _clock.GetUtcNow())
                {
                    value = (T)entry.Value;
                    return true;
                }

                _l1.Remove(l1Key);
            }
        }

        value = null;
        return false;
    }

    private void StoreL1<T>(Guid tenantId, MetadataVersion version, string kind, string key, T value)
        where T : class
    {
        var l1Key = new L1Key(tenantId, version.Epoch, version.Version, kind, key, typeof(T));
        var expiresAt = _clock.GetUtcNow() + L1Lifetime;
        lock (_gate)
        {
            if (!_l1.ContainsKey(l1Key) && _l1.Count >= MaxL1Entries)
            {
                var now = _clock.GetUtcNow();
                foreach (var expired in _l1.Where(e => e.Value.ExpiresAt <= now).Select(e => e.Key).ToList())
                {
                    _l1.Remove(expired);
                }

                if (_l1.Count >= MaxL1Entries)
                {
                    // Bounded on purpose: a flood of distinct keys must not grow this map without limit.
                    _l1.Clear();
                }
            }

            _l1[l1Key] = new L1Entry(value, expiresAt);
        }
    }

    private void PurgeTenant(Guid tenantId)
    {
        lock (_gate)
        {
            foreach (var key in _l1.Keys.Where(k => k.TenantId == tenantId).ToList())
            {
                _l1.Remove(key);
            }
        }
    }

    private readonly record struct L1Key(
        Guid TenantId, string Epoch, long Version, string Kind, string Key, Type ValueType);

    private sealed record L1Entry(object Value, DateTimeOffset ExpiresAt);

    private sealed class KindCounters
    {
        public long Requests;
        public long L1Hits;
        public long L2Hits;
        public long L2Misses;
        public long Bypasses;
        public long DatabaseLoads;
    }
}
