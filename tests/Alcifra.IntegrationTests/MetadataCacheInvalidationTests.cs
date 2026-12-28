using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Notifications;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.IntegrationTests;

// The SaveChanges side of ADR 1273: a metadata write bumps the tenant's cache version AFTER it commits, a
// non-metadata write does not, and a write inside an explicit transaction waits for that transaction's commit;
// a rollback invalidates nothing.
public class MetadataCacheInvalidationTests
{
    private static readonly Guid TenantId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static AlcifraDbContext CreateContext(
        SqliteConnection connection,
        CurrentTenantAccessor accessor,
        RecordingMetadataCache? cache = null,
        MetadataInvalidationQueue? queue = null)
    {
        var builder = new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection);
        if (cache is not null && queue is not null)
        {
            builder.AddInterceptors(new MetadataInvalidationInterceptor(queue, cache));
        }

        return new AlcifraDbContext(
            builder.Options,
            accessor,
            metadataCache: cache,
            metadataInvalidationQueue: queue);
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using var setup = CreateContext(connection, new CurrentTenantAccessor());
        await setup.Database.EnsureCreatedAsync();
        return connection;
    }

    private static async Task SeedTenantAndUserAsync(SqliteConnection connection)
    {
        using var seed = CreateContext(connection, new CurrentTenantAccessor { TenantId = TenantId });
        seed.Tenants.Add(new Tenant { Id = TenantId, Name = "Acme", CreatedAt = DateTimeOffset.UtcNow });
        seed.Users.Add(new User
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Email = "seed@acme.test",
            DisplayName = "Seed",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await seed.SaveChangesAsync();
    }

    [Fact]
    public async Task A_committed_metadata_change_invalidates_its_tenant()
    {
        await using var connection = await OpenAsync();
        await SeedTenantAndUserAsync(connection);
        var cache = new RecordingMetadataCache();

        using (var act = CreateContext(connection, new CurrentTenantAccessor { TenantId = TenantId }, cache))
        {
            act.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                Email = "new@acme.test",
                DisplayName = "New",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await act.SaveChangesAsync();
        }

        var invalidated = Assert.Single(cache.Invalidations);
        Assert.Equal([TenantId], invalidated);
    }

    [Fact]
    public async Task A_non_metadata_write_does_not_invalidate()
    {
        await using var connection = await OpenAsync();
        await SeedTenantAndUserAsync(connection);
        var cache = new RecordingMetadataCache();

        using (var act = CreateContext(connection, new CurrentTenantAccessor { TenantId = TenantId }, cache))
        {
            var user = await act.Users.SingleAsync();
            act.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                RecipientUserId = user.Id,
                Type = NotificationType.ReviewAssigned,
                Title = "Review",
                Body = "b",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await act.SaveChangesAsync();
        }

        Assert.Empty(cache.Invalidations);
    }

    [Fact]
    public async Task A_metadata_write_inside_an_explicit_transaction_invalidates_only_after_commit()
    {
        await using var connection = await OpenAsync();
        await SeedTenantAndUserAsync(connection);
        var cache = new RecordingMetadataCache();
        var queue = new MetadataInvalidationQueue();

        using var act = CreateContext(connection, new CurrentTenantAccessor { TenantId = TenantId }, cache, queue);
        await using var transaction = await act.Database.BeginTransactionAsync();
        act.Groups.Add(new Group { Id = Guid.NewGuid(), TenantId = TenantId, Name = "Late" });
        await act.SaveChangesAsync();

        Assert.Empty(cache.Invalidations);
        // While the invalidation is parked, lookups must bypass the cross-request cache: an uncommitted
        // database state must never be cached under the still-current version.
        Assert.True(act.HasPendingMetadataChanges);
        Assert.True(queue.HasPending);

        await transaction.CommitAsync();

        Assert.False(act.HasPendingMetadataChanges);
        var invalidated = Assert.Single(cache.Invalidations);
        Assert.Equal([TenantId], invalidated);
    }

    [Fact]
    public async Task A_metadata_write_in_a_rolled_back_transaction_invalidates_nothing()
    {
        await using var connection = await OpenAsync();
        await SeedTenantAndUserAsync(connection);
        var cache = new RecordingMetadataCache();
        var queue = new MetadataInvalidationQueue();

        using var act = CreateContext(connection, new CurrentTenantAccessor { TenantId = TenantId }, cache, queue);
        await using var transaction = await act.Database.BeginTransactionAsync();
        act.Groups.Add(new Group { Id = Guid.NewGuid(), TenantId = TenantId, Name = "Rolled back" });
        await act.SaveChangesAsync();
        Assert.True(act.HasPendingMetadataChanges);
        await transaction.RollbackAsync();

        Assert.False(act.HasPendingMetadataChanges);
        Assert.Empty(cache.Invalidations);

        // The queue was discarded: a later unrelated commit must not flush the rolled-back tenant.
        await using var next = await act.Database.BeginTransactionAsync();
        await next.CommitAsync();
        Assert.Empty(cache.Invalidations);
    }

    [Fact]
    public void Every_cached_metadata_entity_is_recognised_and_a_document_is_not()
    {
        var entities = new object[]
        {
            new Mask { Id = Guid.NewGuid(), TenantId = TenantId },
            new MaskVersion { Id = Guid.NewGuid(), TenantId = TenantId, Name = "V" },
            new FieldDefinition { Id = Guid.NewGuid(), TenantId = TenantId, Name = "F" },
            new FieldDefinitionAcceptedMask { Id = Guid.NewGuid(), TenantId = TenantId },
            new MaskAllowedParent { Id = Guid.NewGuid(), TenantId = TenantId },
            new MaskAdmittedChild { Id = Guid.NewGuid(), TenantId = TenantId },
            new Group { Id = Guid.NewGuid(), TenantId = TenantId, Name = "G" },
            new GroupMembership { TenantId = TenantId, UserId = Guid.NewGuid(), GroupId = Guid.NewGuid() },
            new User { Id = Guid.NewGuid(), TenantId = TenantId, Email = "u@acme.test", DisplayName = "U" },
            new Tenant { Id = Guid.NewGuid(), Name = "T" },
            new ServiceAccount
            {
                Id = Guid.NewGuid(), TenantId = TenantId, Name = "SA", OpenIddictApplicationClientId = "sa",
            },
        };

        Assert.All(entities, entity => Assert.True(MetadataChangeDetector.IsMetadataEntity(entity)));
        Assert.False(MetadataChangeDetector.IsMetadataEntity(new Document { Id = Guid.NewGuid(), TenantId = TenantId, Name = "D" }));
    }

    private sealed class RecordingMetadataCache : ITenantMetadataCache
    {
        public List<IReadOnlyCollection<Guid>> Invalidations { get; } = [];

        public Task<T?> GetOrLoadAsync<T>(
            Guid tenantId, string kind, string key, Func<CancellationToken, Task<T?>> load,
            CancellationToken cancellationToken = default)
            where T : class => load(cancellationToken);

        public MetadataCacheSnapshot GetSnapshot() =>
            new(DateTimeOffset.UtcNow, []);

        public Task InvalidateAsync(IReadOnlyCollection<Guid> tenantIds, CancellationToken cancellationToken = default)
        {
            Invalidations.Add([.. tenantIds]);
            return Task.CompletedTask;
        }
    }
}
