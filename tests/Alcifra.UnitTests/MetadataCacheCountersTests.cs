using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Caching;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.UnitTests;

// The metadata cache's per-kind counters (2026-12-28 benchmark measures): every request lands in exactly one
// of L1 hit, L2 hit or database load, and fail-closed paths are visible in Bypasses.
public sealed class MetadataCacheCountersTests
{
    private static readonly Guid TenantId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    [Fact]
    public async Task Without_a_store_every_request_is_a_bypass_and_a_database_load()
    {
        var cache = new TenantMetadataCache(null, NullLogger<TenantMetadataCache>.Instance);
        var value = new TenantFacts(TenantId, TenantStatus.Active, false, true);

        await cache.GetOrLoadAsync(TenantId, "mask", "one", _ => Task.FromResult<TenantFacts?>(value));
        await cache.GetOrLoadAsync(TenantId, "mask", "two", _ => Task.FromResult<TenantFacts?>(value));

        var stats = Assert.Single(cache.GetSnapshot().Kinds);
        Assert.Equal("mask", stats.Kind);
        Assert.Equal(2, stats.Requests);
        Assert.Equal(0, stats.L1Hits);
        Assert.Equal(0, stats.L2Hits);
        Assert.Equal(0, stats.L2Misses);
        Assert.Equal(2, stats.Bypasses);
        Assert.Equal(2, stats.DatabaseLoads);
    }

    [Fact]
    public async Task L1_and_L2_hits_and_misses_are_counted_per_kind()
    {
        var store = new InMemoryMetadataStore();
        var first = new TenantMetadataCache(store, NullLogger<TenantMetadataCache>.Instance);
        var value = new TenantFacts(TenantId, TenantStatus.Active, false, true);

        // First instance: miss the L2 store and load from the database; then hit L1.
        await first.GetOrLoadAsync(TenantId, "mask", "one", _ => Task.FromResult<TenantFacts?>(value));
        await first.GetOrLoadAsync(TenantId, "mask", "one", _ => Task.FromResult<TenantFacts?>(value));

        var mask = Assert.Single(first.GetSnapshot().Kinds);
        Assert.Equal("mask", mask.Kind);
        Assert.Equal(2, mask.Requests);
        Assert.Equal(1, mask.L1Hits);
        Assert.Equal(0, mask.L2Hits);
        Assert.Equal(1, mask.L2Misses);
        Assert.Equal(0, mask.Bypasses);
        Assert.Equal(1, mask.DatabaseLoads);

        // A fresh instance (empty L1) is answered from the shared L2 store without the loader.
        var second = new TenantMetadataCache(store, NullLogger<TenantMetadataCache>.Instance);
        var loads = 0;
        await second.GetOrLoadAsync(TenantId, "mask", "one", _ =>
        {
            loads++;
            return Task.FromResult<TenantFacts?>(value);
        });
        await second.GetOrLoadAsync(TenantId, "group", "g", _ => Task.FromResult<TenantFacts?>(value));

        Assert.Equal(0, loads);
        var kinds = second.GetSnapshot().Kinds;
        var secondMask = kinds.Single(k => k.Kind == "mask");
        Assert.Equal(1, secondMask.Requests);
        Assert.Equal(0, secondMask.L1Hits);
        Assert.Equal(1, secondMask.L2Hits);
        Assert.Equal(0, secondMask.DatabaseLoads);
        var group = kinds.Single(k => k.Kind == "group");
        Assert.Equal(1, group.Requests);
        Assert.Equal(1, group.L2Misses);
        Assert.Equal(1, group.DatabaseLoads);
    }

    [Fact]
    public async Task An_unavailable_store_counts_as_a_bypass()
    {
        var store = new InMemoryMetadataStore { IsAvailable = false };
        var cache = new TenantMetadataCache(store, NullLogger<TenantMetadataCache>.Instance);
        var value = new TenantFacts(TenantId, TenantStatus.Active, false, true);

        await cache.GetOrLoadAsync(TenantId, "mask", "one", _ => Task.FromResult<TenantFacts?>(value));

        var stats = Assert.Single(cache.GetSnapshot().Kinds);
        Assert.Equal(1, stats.Bypasses);
        Assert.Equal(1, stats.DatabaseLoads);
    }

    [Fact]
    public async Task Since_returns_the_delta_between_two_snapshots()
    {
        var cache = new TenantMetadataCache(null, NullLogger<TenantMetadataCache>.Instance);
        var value = new TenantFacts(TenantId, TenantStatus.Active, false, true);
        await cache.GetOrLoadAsync(TenantId, "mask", "one", _ => Task.FromResult<TenantFacts?>(value));
        var first = cache.GetSnapshot();

        await cache.GetOrLoadAsync(TenantId, "mask", "two", _ => Task.FromResult<TenantFacts?>(value));
        await cache.GetOrLoadAsync(TenantId, "mask", "three", _ => Task.FromResult<TenantFacts?>(value));
        var second = cache.GetSnapshot();
        var delta = second.Since(first);

        var stats = Assert.Single(delta.Kinds);
        Assert.Equal(2, stats.Requests);
        Assert.Equal(2, stats.Bypasses);
        Assert.Equal(2, stats.DatabaseLoads);
    }

    private sealed class InMemoryMetadataStore : IMetadataStore
    {
        private readonly Dictionary<(Guid Tenant, MetadataVersion Version, string Kind, string Key), string> _entries = [];
        private readonly Dictionary<Guid, MetadataVersion> _versions = [];

        public bool IsAvailable { get; set; } = true;

        public Task<MetadataVersion> GetVersionAsync(Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult(_versions.TryGetValue(tenantId, out var version)
                ? version
                : _versions[tenantId] = new MetadataVersion("epoch", 0));

        public Task<MetadataVersion> InvalidateAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            var current = _versions.TryGetValue(tenantId, out var version) ? version : new MetadataVersion("epoch", 0);
            var next = current with { Version = current.Version + 1 };
            _versions[tenantId] = next;
            return Task.FromResult(next);
        }

        public Task<string?> GetEntryAsync(Guid tenantId, MetadataVersion version, string kind, string key, CancellationToken cancellationToken) =>
            Task.FromResult(_entries.TryGetValue((tenantId, version, kind, key), out var value) ? value : null);

        public Task SetEntryAsync(Guid tenantId, MetadataVersion version, string kind, string key, string json, TimeSpan ttl, CancellationToken cancellationToken)
        {
            _entries[(tenantId, version, kind, key)] = json;
            return Task.CompletedTask;
        }

        public Task SubscribeInvalidationsAsync(Action<Guid, MetadataVersion> onInvalidated, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
