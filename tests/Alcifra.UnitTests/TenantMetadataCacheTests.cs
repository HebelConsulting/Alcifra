using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Caching;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.UnitTests;

// The versioned tenant metadata cache's own rules (ADR 1273): an entry is served only under the tenant's
// confirmed epoch/version, an invalidation makes every older entry unreachable, the cache fails closed to the
// database whenever the store cannot confirm its state, and a load racing an invalidation never writes under
// the new version.
public class TenantMetadataCacheTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static TenantFacts Facts(string name) => new(TenantA, TenantStatus.Active, false, true);

    private static TenantMetadataCache Cache(FakeMetadataStore store, FakeClock clock) =>
        new(store, NullLogger<TenantMetadataCache>.Instance, clock);

    [Fact]
    public async Task A_miss_loads_once_and_a_second_read_serves_from_L1()
    {
        var store = new FakeMetadataStore();
        var cache = Cache(store, new FakeClock());
        var loads = 0;

        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(Facts("acme"));
        }

        var first = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        var second = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);

        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.Equal(1, loads);
        Assert.Equal(1, store.SetEntryCalls);
        Assert.Equal(1, store.GetEntryCalls);
    }

    [Fact]
    public async Task An_invalidation_bumps_the_version_and_the_next_read_reloads()
    {
        var store = new FakeMetadataStore();
        var cache = Cache(store, new FakeClock());
        var loads = 0;

        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(new TenantFacts(TenantA, TenantStatus.Active, loads == 2, true));
        }

        var first = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        Assert.False(first!.EnforceClearance);

        await cache.InvalidateAsync([TenantA]);

        var second = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        Assert.True(second!.EnforceClearance);
        Assert.Equal(2, loads);
        Assert.Equal(1, store.InvalidateCalls);
    }

    [Fact]
    public async Task L1_entries_expire_after_their_hard_lifetime()
    {
        var store = new FakeMetadataStore();
        var clock = new FakeClock();
        var cache = Cache(store, clock);
        var loads = 0;

        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(Facts("acme"));
        }

        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        clock.Advance(TimeSpan.FromSeconds(31));
        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);

        // L1 expired, so the read consulted the store's L2 entry — and found it, so the database was not loaded.
        Assert.Equal(1, loads);
        Assert.Equal(2, store.GetEntryCalls);
        Assert.Equal(1, store.SetEntryCalls);
    }

    [Fact]
    public async Task An_unavailable_store_falls_back_to_the_database_on_every_read()
    {
        var store = new FakeMetadataStore { IsAvailable = false };
        var cache = Cache(store, new FakeClock());
        var loads = 0;

        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(Facts("acme"));
        }

        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);

        Assert.Equal(2, loads);
        Assert.Equal(0, store.GetVersionCalls);
        Assert.Equal(0, store.SetEntryCalls);
        Assert.Equal(0, store.GetEntryCalls);
    }

    [Fact]
    public async Task A_version_read_failure_falls_back_to_the_database_without_storing_anything()
    {
        var store = new FakeMetadataStore { FailGetVersion = true };
        var cache = Cache(store, new FakeClock());
        var value = Facts("acme");

        var result = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", _ => Task.FromResult<TenantFacts?>(value));

        Assert.Equal(value, result);
        Assert.Equal(0, store.SetEntryCalls);
        Assert.Equal(0, store.GetEntryCalls);
    }

    [Fact]
    public async Task An_entry_read_failure_falls_back_to_the_database()
    {
        var store = new FakeMetadataStore { FailGetEntry = true };
        var cache = Cache(store, new FakeClock());
        var value = Facts("acme");

        var result = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", _ => Task.FromResult<TenantFacts?>(value));

        Assert.Equal(value, result);
        Assert.Equal(0, store.SetEntryCalls);
    }

    [Fact]
    public async Task A_write_failure_returns_the_loaded_value_and_keeps_the_L1_entry()
    {
        var store = new FakeMetadataStore { FailSetEntry = true };
        var cache = Cache(store, new FakeClock());
        var loads = 0;
        var value = Facts("acme");

        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(value);
        }

        var first = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        var second = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);

        Assert.Equal(value, first);
        Assert.Equal(value, second);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task An_invalidation_on_one_instance_reloads_the_other_instances_next_read()
    {
        var store = new FakeMetadataStore();
        var clock = new FakeClock();
        var firstInstance = Cache(store, clock);
        var secondInstance = Cache(store, clock);

        await store.SubscribeInvalidationsAsync(firstInstance.OnInvalidated, CancellationToken.None);
        await store.SubscribeInvalidationsAsync(secondInstance.OnInvalidated, CancellationToken.None);

        var loadsA = 0;
        var value = Facts("first");
        await firstInstance.GetOrLoadAsync(TenantA, "tenant", "facts", _ =>
        {
            loadsA++;
            return Task.FromResult<TenantFacts?>(value);
        });

        // The write ran on the second instance; its invalidation bumps the shared version and tells the first.
        await secondInstance.InvalidateAsync([TenantA]);
        value = new TenantFacts(TenantA, TenantStatus.Active, true, true);

        var reloaded = await firstInstance.GetOrLoadAsync(TenantA, "tenant", "facts", _ =>
        {
            loadsA++;
            return Task.FromResult<TenantFacts?>(value);
        });

        Assert.True(reloaded!.EnforceClearance);
        Assert.Equal(2, loadsA);
    }

    [Fact]
    public async Task A_new_epoch_discards_every_old_entry()
    {
        var store = new FakeMetadataStore();
        var cache = Cache(store, new FakeClock());
        var loads = 0;
        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(Facts("acme"));
        }

        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);

        // A restarted/flushed Valkey: the epoch key is gone, so the next resolve creates a NEW epoch.
        store.FlushEpochs();

        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task A_tenant_cannot_receive_another_tenants_entry()
    {
        var store = new FakeMetadataStore();
        var cache = Cache(store, new FakeClock());
        var forA = new TenantFacts(TenantA, TenantStatus.Active, false, true);
        var forB = new TenantFacts(TenantB, TenantStatus.Active, true, false);

        var a = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", _ => Task.FromResult<TenantFacts?>(forA));
        var b = await cache.GetOrLoadAsync(TenantB, "tenant", "facts", _ => Task.FromResult<TenantFacts?>(forB));

        Assert.Equal(forA, a);
        Assert.Equal(forB, b);
    }

    [Fact]
    public async Task An_invalidation_during_a_load_never_stores_the_stale_value_under_the_new_version()
    {
        var store = new FakeMetadataStore();
        var cache = Cache(store, new FakeClock());
        var oldValue = new TenantFacts(TenantA, TenantStatus.Active, false, true);
        var newValue = new TenantFacts(TenantA, TenantStatus.Active, true, true);
        var loads = 0;

        // Simulates a concurrent writer: the version advances while the loader is still reading the old state.
        var first = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", async _ =>
        {
            loads++;
            await store.InvalidateAsync(TenantA, CancellationToken.None);
            return oldValue;
        });

        Assert.Equal(oldValue, first);

        var second = await cache.GetOrLoadAsync(TenantA, "tenant", "facts", _ =>
        {
            loads++;
            return Task.FromResult<TenantFacts?>(newValue);
        });

        Assert.Equal(newValue, second);
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task A_null_loaded_value_is_returned_but_not_cached()
    {
        var store = new FakeMetadataStore();
        var cache = Cache(store, new FakeClock());
        var loads = 0;

        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(null);
        }

        Assert.Null(await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load));
        Assert.Null(await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load));
        Assert.Equal(2, loads);
        Assert.Equal(0, store.SetEntryCalls);
    }

    [Fact]
    public async Task An_invalidation_failure_never_throws_and_drops_the_local_entries()
    {
        var store = new FakeMetadataStore();
        var cache = Cache(store, new FakeClock());
        var loads = 0;
        Task<TenantFacts?> Load(CancellationToken _)
        {
            loads++;
            return Task.FromResult<TenantFacts?>(Facts("acme"));
        }

        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        store.FailInvalidate = true;

        await cache.InvalidateAsync([TenantA]);

        // Local L1 was purged; the failed bump falls back to the next read consulting the store entry/DB.
        store.FailInvalidate = false;
        await cache.GetOrLoadAsync(TenantA, "tenant", "facts", Load);
        Assert.Equal(1, loads); // L2 still held the entry under the unchanged version
        Assert.Equal(2, store.GetEntryCalls);
    }

    [Fact]
    public void Every_cached_shape_round_trips_through_the_serializer()
    {
        var containment = new MaskContainmentSnapshot(
            [Guid.NewGuid()],
            new Dictionary<Guid, List<Guid>> { [Guid.NewGuid()] = [Guid.NewGuid()] },
            new Dictionary<Guid, List<Guid>> { [Guid.NewGuid()] = [Guid.NewGuid()] },
            [Guid.NewGuid()],
            [Guid.NewGuid()],
            new Dictionary<Guid, string> { [Guid.NewGuid()] = "Name" },
            new Dictionary<Guid, string> { [Guid.NewGuid()] = "icon" },
            [Guid.NewGuid()],
            new Dictionary<Guid, List<string>> { [Guid.NewGuid()] = ["Required"] },
            new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() });

        var json = JsonSerializer.Serialize(containment);
        var back = JsonSerializer.Deserialize<MaskContainmentSnapshot>(json);

        Assert.NotNull(back);
        Assert.Equal(containment.Names, back!.Names);
        Assert.Equal(containment.CurrentVersions, back.CurrentVersions);
        Assert.Equal(containment.RequiredFields, back.RequiredFields);
        Assert.Equal(containment.AdmittedChildren, back.AdmittedChildren);

        var facts = new TenantFacts(TenantA, TenantStatus.Active, true, false);
        var factsJson = JsonSerializer.Serialize(facts);
        Assert.Equal(facts, JsonSerializer.Deserialize<TenantFacts>(factsJson));

        var maskFacts = new MaskFacts(Guid.NewGuid(), true, false, "Contract", "Representative");
        Assert.Equal(maskFacts, JsonSerializer.Deserialize<MaskFacts>(JsonSerializer.Serialize(maskFacts)));

        var groupFacts = new GroupFacts(Guid.NewGuid(), null, false, true, 2, SystemRightsSet.None with { CanExport = true });
        var principal = new UserPrincipalFacts(
            Guid.NewGuid(), TenantA, true, false, 3, true, SystemRightsSet.None, facts);
        Assert.Equal(principal, JsonSerializer.Deserialize<UserPrincipalFacts>(JsonSerializer.Serialize(principal)));

        var effectiveGroups = new EffectiveGroups([groupFacts.Id], [groupFacts]);
        var backGroups = JsonSerializer.Deserialize<EffectiveGroups>(JsonSerializer.Serialize(effectiveGroups));
        Assert.NotNull(backGroups);
        Assert.Equal(effectiveGroups.Ids, backGroups!.Ids);
        Assert.Equal(effectiveGroups.Groups, backGroups.Groups);
        Assert.True(backGroups.AnyCanAccessWithoutGrant);
        Assert.Equal(3, backGroups.MaxClearanceRank + 1);

        var serviceAccount = new ServiceAccountPrincipal(
            Guid.NewGuid(), TenantA, true, 1, false, true, true, false, true, facts);
        Assert.Equal(serviceAccount, JsonSerializer.Deserialize<ServiceAccountPrincipal>(JsonSerializer.Serialize(serviceAccount)));
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeMetadataStore : IMetadataStore
    {
        private readonly Dictionary<Guid, MetadataVersion> _versions = [];
        private readonly Dictionary<string, string> _entries = [];
        private readonly List<Action<Guid, MetadataVersion>> _subscribers = [];

        public bool IsAvailable { get; set; } = true;
        public bool FailGetVersion { get; set; }
        public bool FailGetEntry { get; set; }
        public bool FailSetEntry { get; set; }
        public bool FailInvalidate { get; set; }

        public int GetVersionCalls { get; private set; }
        public int InvalidateCalls { get; private set; }
        public int GetEntryCalls { get; private set; }
        public int SetEntryCalls { get; private set; }

        public void FlushEpochs() => _versions.Clear();

        public Task<MetadataVersion> GetVersionAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            GetVersionCalls++;
            if (FailGetVersion)
            {
                throw new InvalidOperationException("store unavailable");
            }

            if (!_versions.TryGetValue(tenantId, out var version))
            {
                version = new MetadataVersion(Guid.NewGuid().ToString("N"), 0);
                _versions[tenantId] = version;
            }

            return Task.FromResult(version);
        }

        public Task<MetadataVersion> InvalidateAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            InvalidateCalls++;
            if (FailInvalidate)
            {
                throw new InvalidOperationException("store unavailable");
            }

            var current = _versions.TryGetValue(tenantId, out var existing)
                ? existing
                : new MetadataVersion(Guid.NewGuid().ToString("N"), 0);
            var next = new MetadataVersion(current.Epoch, current.Version + 1);
            _versions[tenantId] = next;
            foreach (var subscriber in _subscribers.ToList())
            {
                subscriber(tenantId, next);
            }

            return Task.FromResult(next);
        }

        public Task<string?> GetEntryAsync(
            Guid tenantId, MetadataVersion version, string kind, string key, CancellationToken cancellationToken)
        {
            GetEntryCalls++;
            if (FailGetEntry)
            {
                throw new InvalidOperationException("store unavailable");
            }

            _entries.TryGetValue(EntryKey(tenantId, version, kind, key), out var json);
            return Task.FromResult(json);
        }

        public Task SetEntryAsync(
            Guid tenantId, MetadataVersion version, string kind, string key, string json, TimeSpan ttl,
            CancellationToken cancellationToken)
        {
            SetEntryCalls++;
            if (FailSetEntry)
            {
                throw new InvalidOperationException("store unavailable");
            }

            _entries[EntryKey(tenantId, version, kind, key)] = json;
            return Task.CompletedTask;
        }

        public Task SubscribeInvalidationsAsync(
            Action<Guid, MetadataVersion> onInvalidated, CancellationToken cancellationToken)
        {
            _subscribers.Add(onInvalidated);
            return Task.CompletedTask;
        }

        private static string EntryKey(Guid tenantId, MetadataVersion version, string kind, string key) =>
            $"{tenantId:N}|{version.Epoch}|{version.Version}|{kind}|{key}";
    }
}
