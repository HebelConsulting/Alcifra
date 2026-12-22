using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.IntegrationTests;

public class RequestLookupCacheTests
{
    private static DbContextOptions<AlcifraDbContext> OptionsFor(SqliteConnection connection) =>
        new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new DatabaseCommandTimingInterceptor(
                new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.MaxValue),
                NullLogger.Instance))
            .Options;

    private sealed record Seed(
        SqliteConnection Connection,
        DbContextOptions<AlcifraDbContext> Options,
        Guid TenantId,
        Guid UserId,
        Guid GroupId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static async Task<Seed> SeedUserAsync()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = OptionsFor(connection);
        var accessor = new CurrentTenantAccessor();
        using (var setup = new AlcifraDbContext(options, accessor))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        using (var seed = new AlcifraDbContext(options, accessor))
        {
            accessor.TenantId = tenantId;
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Cache Tenant", CreatedAt = DateTimeOffset.UtcNow });
            seed.Users.Add(new User
            {
                Id = userId,
                TenantId = tenantId,
                Email = "user@example.test",
                DisplayName = "User",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            seed.Groups.Add(new Group { Id = groupId, TenantId = tenantId, Name = "Readers", CreatedAt = DateTimeOffset.UtcNow });
            seed.GroupMemberships.Add(new GroupMembership { TenantId = tenantId, GroupId = groupId, UserId = userId });
            await seed.SaveChangesAsync();
        }

        return new Seed(connection, options, tenantId, userId, groupId);
    }

    [Fact]
    public async Task SaveChanges_clears_the_request_cache_and_the_next_lookup_sees_the_write()
    {
        await using var seed = await SeedUserAsync();
        var accessor = new CurrentTenantAccessor { TenantId = seed.TenantId };
        var cache = new RequestLookupCache();
        await using var db = new AlcifraDbContext(seed.Options, accessor, lookupCache: cache);

        var resolver = new UserSystemRightsResolver(db);
        Assert.False((await resolver.GetEffectiveSystemRightsAsync(seed.UserId)).CanManageUsers);

        using (var trace = RequestPhaseTrace.BeginScope())
        {
            Assert.False((await resolver.GetEffectiveSystemRightsAsync(seed.UserId)).CanManageUsers);
            Assert.Equal(0, trace.Trace.DbCommands);
        }

        var group = await db.Groups.SingleAsync(g => g.Id == seed.GroupId);
        group.CanManageUsers = true;
        await db.SaveChangesAsync();

        using (var trace = RequestPhaseTrace.BeginScope())
        {
            Assert.True((await resolver.GetEffectiveSystemRightsAsync(seed.UserId)).CanManageUsers);
            Assert.True(trace.Trace.DbCommands > 0, "a write must clear the cache so the next lookup reloads");
        }

        cache.Set("probe", "value");
        await db.SaveChangesAsync();
        Assert.False(cache.TryGet<string>("probe", out _));
    }

    [Fact]
    public async Task Values_are_consistent_within_a_request_and_not_shared_between_requests()
    {
        await using var seed = await SeedUserAsync();

        var tenantA = new CurrentTenantAccessor { TenantId = seed.TenantId };
        var cacheA = new RequestLookupCache();
        await using var requestA = new AlcifraDbContext(seed.Options, tenantA, lookupCache: cacheA);
        var resolverA = new UserSystemRightsResolver(requestA);
        Assert.False((await resolverA.GetEffectiveSystemRightsAsync(seed.UserId)).CanManageUsers);

        // Another request writes the new right while request A still holds its cache.
        var tenantB = new CurrentTenantAccessor { TenantId = seed.TenantId };
        await using (var requestB = new AlcifraDbContext(seed.Options, tenantB, lookupCache: new RequestLookupCache()))
        {
            var group = await requestB.Groups.SingleAsync(g => g.Id == seed.GroupId);
            group.CanManageUsers = true;
            await requestB.SaveChangesAsync();
        }

        using (var trace = RequestPhaseTrace.BeginScope())
        {
            Assert.False((await resolverA.GetEffectiveSystemRightsAsync(seed.UserId)).CanManageUsers);
            Assert.Equal(0, trace.Trace.DbCommands);
        }

        // The next request gets a fresh cache and sees the committed change.
        var tenantC = new CurrentTenantAccessor { TenantId = seed.TenantId };
        await using var requestC = new AlcifraDbContext(seed.Options, tenantC, lookupCache: new RequestLookupCache());
        using (var trace = RequestPhaseTrace.BeginScope())
        {
            Assert.True((await new UserSystemRightsResolver(requestC).GetEffectiveSystemRightsAsync(seed.UserId)).CanManageUsers);
            Assert.True(trace.Trace.DbCommands > 0);
        }
    }

    [Fact]
    public async Task Tenant_scoped_lookups_do_not_leak_across_tenants()
    {
        await using var seed = await SeedUserAsync();
        var tenantIdB = Guid.NewGuid();
        var accessor = new CurrentTenantAccessor { TenantId = seed.TenantId };
        var cache = new RequestLookupCache();
        await using var db = new AlcifraDbContext(seed.Options, accessor, lookupCache: cache);

        var facts = await PrincipalLookup.GetUserAsync(db, seed.UserId);
        Assert.Equal(seed.TenantId, facts.TenantId);

        // Same context and cache, different ambient tenant: the query filter hides the user and the cache key
        // includes the tenant, so A's cached facts are never returned for B.
        accessor.TenantId = tenantIdB;
        await Assert.ThrowsAsync<InvalidOperationException>(() => PrincipalLookup.GetUserAsync(db, seed.UserId));

        accessor.TenantId = seed.TenantId;
        Assert.Same(facts, await PrincipalLookup.GetUserAsync(db, seed.UserId));
    }

    [Fact]
    public async Task Mask_containment_rules_are_cached_per_tenant_not_across_tenants()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = OptionsFor(connection);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var accessor = new CurrentTenantAccessor();
        using (var setup = new AlcifraDbContext(options, accessor))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        using (var seed = new AlcifraDbContext(options, accessor))
        {
            accessor.TenantId = tenantA;
            seed.Tenants.Add(new Tenant { Id = tenantA, Name = "A", CreatedAt = DateTimeOffset.UtcNow });
            seed.Tenants.Add(new Tenant { Id = tenantB, Name = "B", CreatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
            await new WellKnownMaskSeeder(seed, NullLogger<WellKnownMaskSeeder>.Instance).EnsureWellKnownMasksAsync(tenantA);
            await new WellKnownMaskSeeder(seed, NullLogger<WellKnownMaskSeeder>.Instance).EnsureWellKnownMasksAsync(tenantB);
            seed.MaskAdmittedChildren.Add(new MaskAdmittedChild
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                FolderMaskId = WellKnownMaskIds.Folder,
                ChildMaskId = WellKnownMaskIds.Contact,
            });
            await seed.SaveChangesAsync();
        }

        var cache = new RequestLookupCache();
        await using var db = new AlcifraDbContext(options, accessor, lookupCache: cache);
        var provider = new MaskContainmentProvider();

        var rulesA = await provider.ForAsync(db, tenantA, CancellationToken.None);
        var rulesA2 = await provider.ForAsync(db, tenantA, CancellationToken.None);
        var rulesB = await provider.ForAsync(db, tenantB, CancellationToken.None);

        Assert.Same(rulesA, rulesA2);
        Assert.Contains(WellKnownMaskIds.Contact, rulesA.AdmittedBy(WellKnownMaskIds.Folder));
        Assert.DoesNotContain(WellKnownMaskIds.Contact, rulesB.AdmittedBy(WellKnownMaskIds.Folder));
    }

    [Fact]
    public async Task Cache_is_concurrency_safe_and_a_cleared_inflight_load_is_not_stored()
    {
        var cache = new RequestLookupCache();

        var values = await Task.WhenAll(Enumerable.Range(0, 128).Select(i =>
            cache.GetOrAddAsync($"key-{i}", _ => Task.FromResult(i))));
        Assert.Equal(Enumerable.Range(0, 128), values);
        Assert.Equal(64, await cache.GetOrAddAsync("shared", _ => Task.FromResult(64)));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = cache.GetOrAddAsync("late", async _ =>
        {
            started.SetResult();
            return await gate.Task;
        });
        await started.Task;
        cache.Clear();
        gate.SetResult(1);
        Assert.Equal(1, await pending);

        // The late result was not stored after Clear; a fresh caller must load again.
        var reloaded = await cache.GetOrAddAsync("late", _ => Task.FromResult(2));
        Assert.Equal(2, reloaded);

        cache.Set("only-here", "yes");
        var other = new RequestLookupCache();
        Assert.False(other.TryGet<string>("only-here", out _));
        Assert.True(cache.TryGet<string>("only-here", out var found));
        Assert.Equal("yes", found);
    }

    [Fact]
    public void AddInfrastructure_registers_the_cache_as_scoped()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=test;Username=test;Password=test",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

        var descriptor = Assert.Single(services, d => d.ServiceType == typeof(RequestLookupCache));
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
    }
}
