using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Caching;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// The real Valkey adapter for the versioned tenant metadata cache (ADR 1273): one server, two instances, an
// invalidation on one reloads the other; L2 serves a third instance from Valkey without the database; and a
// Valkey that cannot be reached keeps the cache fail-closed (every read loads from the database).
[Trait("Area", "e2e-2")]
public class TenantMetadataCacheValkeyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Two_instances_share_the_versioned_cache_and_an_invalidation_reloads_the_peer()
    {
        await using var valkey = new ContainerBuilder()
            .WithImage("valkey/valkey:8.1.1-alpine")
            .WithPortBinding(6379, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(6379))
            .Build();
        await valkey.StartAsync();

        var address = $"{valkey.Hostname}:{valkey.GetMappedPublicPort(6379)}";
        using var firstConnection = await ConnectionMultiplexer.ConnectAsync(address);
        using var secondConnection = await ConnectionMultiplexer.ConnectAsync(address);
        var first = Cache(firstConnection);
        var second = Cache(secondConnection);
        var tenant = Guid.NewGuid();
        var current = new TenantFacts(tenant, TenantStatus.Active, false, true);
        var loadsOnFirst = 0;

        // Instance one loads and caches (L1 + L2).
        var firstValue = await first.Cache.GetOrLoadAsync(tenant, "tenant", "facts", _ =>
        {
            Interlocked.Increment(ref loadsOnFirst);
            return Task.FromResult<TenantFacts?>(current);
        });
        Assert.Equal(current, firstValue);

        // A third instance (fresh L1) is served from Valkey's L2 without touching the database.
        using var thirdConnection = await ConnectionMultiplexer.ConnectAsync(address);
        var third = Cache(thirdConnection);
        var loadsOnThird = 0;
        var fromL2 = await third.Cache.GetOrLoadAsync(tenant, "tenant", "facts", _ =>
        {
            Interlocked.Increment(ref loadsOnThird);
            return Task.FromResult<TenantFacts?>(current);
        });
        Assert.Equal(current, fromL2);
        Assert.Equal(0, loadsOnThird);

        // Instance two commits a metadata change: its invalidation bumps the shared version (and publishes).
        current = new TenantFacts(tenant, TenantStatus.Active, true, true);
        await second.Cache.InvalidateAsync([tenant]);

        var reloaded = await first.Cache.GetOrLoadAsync(tenant, "tenant", "facts", _ =>
        {
            Interlocked.Increment(ref loadsOnFirst);
            return Task.FromResult<TenantFacts?>(current);
        });

        Assert.True(reloaded!.EnforceClearance);
        Assert.Equal(2, loadsOnFirst);

        // The third instance crosses the version boundary too: its old L1 entry (version 0) is unreachable, and
        // it reads the fresh version-1 entry the first instance wrote to L2 — no database load on either.
        var thirdReloaded = await third.Cache.GetOrLoadAsync(tenant, "tenant", "facts", _ =>
        {
            Interlocked.Increment(ref loadsOnThird);
            return Task.FromResult<TenantFacts?>(current);
        });
        Assert.True(thirdReloaded!.EnforceClearance);
        Assert.Equal(0, loadsOnThird);
    }

    [Fact]
    public async Task An_unreachable_valkey_keeps_the_cache_fail_closed()
    {
        var options = ConfigurationOptions.Parse("127.0.0.1:1");
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 100;
        options.AsyncTimeout = 200;
        options.SyncTimeout = 200;
        using var unreachable = await ConnectionMultiplexer.ConnectAsync(options);
        var store = new ValkeyMetadataStore(unreachable, NullLogger<ValkeyMetadataStore>.Instance);
        var cache = new TenantMetadataCache(store, NullLogger<TenantMetadataCache>.Instance);
        var tenant = Guid.NewGuid();
        var loads = 0;

        Task<TenantFacts?> Load(CancellationToken _)
        {
            Interlocked.Increment(ref loads);
            return Task.FromResult<TenantFacts?>(new TenantFacts(tenant, TenantStatus.Active, false, true));
        }

        await cache.GetOrLoadAsync(tenant, "tenant", "facts", Load).WaitAsync(Timeout);
        await cache.GetOrLoadAsync(tenant, "tenant", "facts", Load).WaitAsync(Timeout);

        Assert.False(store.IsAvailable);
        Assert.Equal(2, loads);
    }

    private static (ValkeyMetadataStore Store, TenantMetadataCache Cache) Cache(IConnectionMultiplexer connection)
    {
        var store = new ValkeyMetadataStore(connection, NullLogger<ValkeyMetadataStore>.Instance);
        var cache = new TenantMetadataCache(store, NullLogger<TenantMetadataCache>.Instance);
        store.SubscribeInvalidationsAsync(cache.OnInvalidated, CancellationToken.None).GetAwaiter().GetResult();
        return (store, cache);
    }
}
