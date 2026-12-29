using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Api.Audience;
using Alcifra.Api.Certificates;
using Alcifra.Api.Documents;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.PasswordStores;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Audit;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Audit;
using Alcifra.Infrastructure.LegalHolds;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Infrastructure.Search;
using Xunit.Abstractions;

namespace Alcifra.IntegrationTests;

// The upload row returned by create/finalize is built by DocumentSummaryRowBuilder.BuildSingleAsync.
// It must not cost as much as a folder listing: no parent-kind query for masks that cannot have a personal
// kind, and the governing ACL scope already resolved by the rights check must survive the save (#3107).
public class DocumentSummaryRowBuildCostTests(ITestOutputHelper output)
{
    private sealed class Fixture : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required DbContextOptions<AlcifraDbContext> Options { get; init; }
        public required Guid TenantId { get; init; }
        public required Guid UserId { get; init; }
        public required Guid RootId { get; init; }
        public required Guid FolderId { get; init; }
        public required Guid ChildId { get; init; }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static async Task<Fixture> SeedAsync()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new DatabaseCommandTimingInterceptor(
                new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.MaxValue), NullLogger.Instance))
            .Options;
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var containerId = Guid.NewGuid();
        var folderId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var tenantAccessor = new CurrentTenantAccessor { TenantId = tenantId };
        using (var setup = new AlcifraDbContext(options, tenantAccessor))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        using (var seed = new AlcifraDbContext(options, tenantAccessor, lookupCache: new RequestLookupCache()))
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Cost Tenant", CreatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
            await new WellKnownMaskSeeder(seed, NullLogger<WellKnownMaskSeeder>.Instance)
                .EnsureWellKnownMasksAsync(tenantId);
            var folderVersionId = await seed.MaskVersions
                .Where(v => v.MaskId == WellKnownMaskIds.Folder && v.IsCurrent)
                .Select(v => v.Id)
                .SingleAsync();
            seed.Users.Add(new User
            {
                Id = userId,
                TenantId = tenantId,
                Email = "cost@example.test",
                DisplayName = "Cost User",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            seed.Groups.Add(new Group
            {
                Id = groupId,
                TenantId = tenantId,
                Name = "Cost Group",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            seed.GroupMemberships.Add(new GroupMembership { TenantId = tenantId, GroupId = groupId, UserId = userId });
            // The benchmark's upload folder is three levels below the repository root (root → container →
            // account folder → uploaded document); the ACL lives on the root.
            seed.Documents.AddRange(
                new Document { Id = rootId, TenantId = tenantId, Name = "Root", MaskVersionId = folderVersionId, CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow },
                new Document { Id = containerId, TenantId = tenantId, ParentId = rootId, Name = "Container", MaskVersionId = folderVersionId, CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow },
                new Document { Id = folderId, TenantId = tenantId, ParentId = containerId, Name = "Folder", MaskVersionId = folderVersionId, CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow },
                new Document { Id = childId, TenantId = tenantId, ParentId = folderId, Name = "Child", MaskVersionId = folderVersionId, CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow });
            seed.AclEntries.Add(new AclEntry
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                DocumentId = rootId,
                GroupId = groupId,
                CanSee = true,
                CanReadContent = true,
                CanEditContent = true,
                CanEditIndexData = true,
                CanDelete = true,
                CanCreateSubItems = true,
                CanManagePermissions = true,
                CanMove = true,
                CanAnnotate = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        return new Fixture
        {
            Connection = connection,
            Options = options,
            TenantId = tenantId,
            UserId = userId,
            RootId = rootId,
            FolderId = folderId,
            ChildId = childId,
        };
    }

    private static async Task<(DocumentSummaryRowBuilder Builder, AlcifraDbContext Db)> CreateBuilderAsync(Fixture fixture)
    {
        var tenant = new CurrentTenantAccessor { TenantId = fixture.TenantId };
        var user = new CurrentUserAccessor { UserId = fixture.UserId };
        var db = new AlcifraDbContext(fixture.Options, tenant, lookupCache: new RequestLookupCache());
        var rights = new EffectiveRightsCalculator(db);
        var serviceAccount = new CurrentServiceAccountAccessor();
        var access = new DocumentAccessService(db, rights, serviceAccount, user, new UserSystemRightsResolver(db), new LegalHoldService(db));
        var containment = new MaskContainmentProvider();
        var davKinds = new DavCollectionKindRegistry([]);
        var services = new ServiceCollection().BuildServiceProvider();
        var readerCertificates = new ReaderCertificateSet(
            new ModuleReaderCertificates(db, services, NullLogger<ModuleReaderCertificates>.Instance),
            NullLogger<ReaderCertificateSet>.Instance);
        var audience = new ContentAudience(db, rights, readerCertificates, new PasswordStoreTree(db), user, NullLogger<ContentAudience>.Instance);
        var encryptedFor = new EncryptedForCaller(db, audience, null!, user);
        var builder = new DocumentSummaryRowBuilder(
            db, access, containment, tenant, user, [], davKinds, encryptedFor, NullLogger<DocumentSummaryRowBuilder>.Instance);
        return (builder, db);
    }

    [Fact]
    public async Task Build_single_uses_the_carried_acl_scope_and_skips_the_parent_kind_query()
    {
        await using var fixture = await SeedAsync();
        var (builder, db) = await CreateBuilderAsync(fixture);
        await using (db)
        {
            AclScopeLookup.Prime(db, fixture.ChildId, fixture.RootId);
            using var trace = RequestPhaseTrace.BeginScope();
            var row = await builder.BuildSingleAsync(fixture.ChildId, CancellationToken.None);
            Assert.NotNull(row);
            Assert.Equal("Child", row.Name);
            Assert.True(row.CanCreateChildren);
            Assert.True(row.CanEditContent);
            output.WriteLine($"primed BuildSingleAsync: {trace.Trace.DbCommands} DbCommands");
            Assert.True(trace.Trace.DbCommands <= 7, $"primed BuildSingleAsync: {trace.Trace.DbCommands} DbCommands");
        }
    }

    [Fact]
    public async Task Build_single_without_a_carried_scope_walks_the_ancestors_and_costs_three_more_commands()
    {
        await using var fixture = await SeedAsync();
        var (unprimedBuilder, unprimedDb) = await CreateBuilderAsync(fixture);
        int unprimed;
        await using (unprimedDb)
        {
            using var trace = RequestPhaseTrace.BeginScope();
            Assert.NotNull(await unprimedBuilder.BuildSingleAsync(fixture.ChildId, CancellationToken.None));
            unprimed = trace.Trace.DbCommands;
            output.WriteLine($"unprimed BuildSingleAsync: {unprimed} DbCommands");
            Assert.True(unprimed <= 10, $"unprimed BuildSingleAsync: {unprimed} DbCommands");
        }

        var (primedBuilder, primedDb) = await CreateBuilderAsync(fixture);
        int primed;
        await using (primedDb)
        {
            AclScopeLookup.Prime(primedDb, fixture.ChildId, fixture.RootId);
            using var trace = RequestPhaseTrace.BeginScope();
            Assert.NotNull(await primedBuilder.BuildSingleAsync(fixture.ChildId, CancellationToken.None));
            primed = trace.Trace.DbCommands;
            output.WriteLine($"primed BuildSingleAsync: {primed} DbCommands");
        }

        Assert.Equal(3, unprimed - primed);
    }

    [Fact]
    public async Task Caller_rights_check_leaves_the_governing_scope_cached_for_carrying_across_a_save()
    {
        await using var fixture = await SeedAsync();
        var tenant = new CurrentTenantAccessor { TenantId = fixture.TenantId };
        var user = new CurrentUserAccessor { UserId = fixture.UserId };
        await using var db = new AlcifraDbContext(fixture.Options, tenant, lookupCache: new RequestLookupCache());
        var access = new DocumentAccessService(
            db, new EffectiveRightsCalculator(db), new CurrentServiceAccountAccessor(), user,
            new UserSystemRightsResolver(db), new LegalHoldService(db));

        var rights = await access.GetCallerRightsAsync(fixture.FolderId, CancellationToken.None);
        Assert.True(rights.CanCreateSubItems);
        Assert.True(AclScopeLookup.TryGetCached(db, fixture.FolderId, out var scope));
        Assert.Equal(fixture.RootId, scope);
    }

    [Fact]
    public async Task Child_creation_carries_the_parent_scope_past_the_audit_save()
    {
        await using var fixture = await SeedAsync();
        var tenant = new CurrentTenantAccessor { TenantId = fixture.TenantId };
        var user = new CurrentUserAccessor { UserId = fixture.UserId };
        await using var db = new AlcifraDbContext(fixture.Options, tenant, lookupCache: new RequestLookupCache());
        var access = new DocumentAccessService(
            db, new EffectiveRightsCalculator(db), new CurrentServiceAccountAccessor(), user,
            new UserSystemRightsResolver(db), new LegalHoldService(db));
        var operation = new DocumentChildCreationOperation(
            db, access, new MaskContainmentProvider(), null!, null!, NoOpDocumentIndexQueue.Instance,
            NoOpAuditRecorder.Instance);

        var created = await operation.CreateAsync(
            new DocumentChildCreateInput(fixture.FolderId, "Created child", EnqueueIndex: false),
            origin: null, CancellationToken.None);

        Assert.False(created.Existing);
        Assert.True(AclScopeLookup.TryGetCached(db, created.DocumentId, out var scope));
        Assert.Equal(fixture.RootId, scope);
    }

    [Fact]
    public async Task Child_creation_commits_document_outbox_and_audit_together()
    {
        await using var fixture = await SeedAsync();
        var tenant = new CurrentTenantAccessor { TenantId = fixture.TenantId };
        var user = new CurrentUserAccessor { UserId = fixture.UserId };
        await using var db = new AlcifraDbContext(fixture.Options, tenant, lookupCache: new RequestLookupCache());
        var access = new DocumentAccessService(
            db, new EffectiveRightsCalculator(db), new CurrentServiceAccountAccessor(), user,
            new UserSystemRightsResolver(db), new LegalHoldService(db));
        var audit = new AuditRecorder(
            db, user, new CurrentServiceAccountAccessor(), new CurrentPlatformAdministratorAccessor(), tenant,
            new CurrentImpersonationAccessor(), new CurrentSystemActorAccessor(), TimeProvider.System,
            NullLogger<AuditRecorder>.Instance);
        var operation = new DocumentChildCreationOperation(
            db, access, new MaskContainmentProvider(), null!, null!, new SearchIndexOutboxQueue(db, tenant), audit);

        using var trace = RequestPhaseTrace.BeginScope();
        var created = await operation.CreateAsync(
            new DocumentChildCreateInput(fixture.FolderId, "Atomic child", EnqueueIndex: true),
            origin: null, CancellationToken.None);

        var commands = trace.Trace.DbCommands;
        output.WriteLine($"child creation with outbox + audit: {commands} DbCommands");
        Assert.True(commands <= 22, $"child creation with outbox + audit: {commands} DbCommands");
        Assert.False(created.Existing);
        Assert.Equal(1, await db.SearchIndexOutbox.CountAsync(o => o.DocumentId == created.DocumentId));
        Assert.Equal(1, await db.AuditEvents.IgnoreQueryFilters().CountAsync(e => e.TargetId == created.DocumentId));
        Assert.True(AclScopeLookup.TryGetCached(db, created.DocumentId, out var scope));
        Assert.Equal(fixture.RootId, scope);
    }

    [Fact]
    public async Task Child_creation_rolls_back_the_document_and_outbox_when_the_audit_append_fails()
    {
        await using var fixture = await SeedAsync();
        var tenant = new CurrentTenantAccessor { TenantId = fixture.TenantId };
        var user = new CurrentUserAccessor { UserId = fixture.UserId };
        await using (var db = new AlcifraDbContext(fixture.Options, tenant, lookupCache: new RequestLookupCache()))
        {
            var access = new DocumentAccessService(
                db, new EffectiveRightsCalculator(db), new CurrentServiceAccountAccessor(), user,
                new UserSystemRightsResolver(db), new LegalHoldService(db));
            var operation = new DocumentChildCreationOperation(
                db, access, new MaskContainmentProvider(), null!, null!, new SearchIndexOutboxQueue(db, tenant),
                new ThrowingAuditRecorder());

            await Assert.ThrowsAsync<InvalidOperationException>(() => operation.CreateAsync(
                new DocumentChildCreateInput(fixture.FolderId, "Rolled back child", EnqueueIndex: true),
                origin: null, CancellationToken.None));
        }

        await using var read = new AlcifraDbContext(fixture.Options, tenant, lookupCache: new RequestLookupCache());
        Assert.False(await read.Documents.IgnoreQueryFilters().AnyAsync(d => d.Name == "Rolled back child"));
        Assert.False(await read.SearchIndexOutbox.AnyAsync());
    }

    private sealed class ThrowingAuditRecorder : IAuditRecorder
    {
        public Task RecordAsync(string action, string? targetType = null, Guid? targetId = null,
            string? targetName = null, string? details = null, Guid? tenantId = null,
            CancellationToken cancellationToken = default, AuditOfflineOrigin? offlineOrigin = null) =>
            throw new InvalidOperationException("audit append failed");

        public Task RecordForActorAsync(AuditActorType actorType, Guid actorId, string actorName, Guid tenantId,
            string action, string? targetType = null, Guid? targetId = null, string? targetName = null,
            string? details = null, CancellationToken cancellationToken = default, AuditOfflineOrigin? offlineOrigin = null) =>
            throw new InvalidOperationException("audit append failed");
    }

    [Theory]
    [InlineData("Folder", false)]
    [InlineData("BasicEntry", false)]
    [InlineData("MyDocuments", true)]
    [InlineData("Calendar", true)]
    [InlineData("Addressbook", true)]
    [InlineData("Mailbox", true)]
    [InlineData("PasswordStore", true)]
    [InlineData("Notebook", true)]
    public void Only_personal_kind_masks_need_the_parent_query(string maskName, bool expected)
    {
        var maskId = typeof(WellKnownMaskIds).GetField(maskName)!.GetValue(null) as Guid?;
        Assert.NotNull(maskId);
        Assert.Equal(expected, PersonalKindRule.NeedsParent(maskId));
    }
}
