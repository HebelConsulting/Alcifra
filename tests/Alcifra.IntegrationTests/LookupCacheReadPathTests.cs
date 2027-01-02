using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Api.Audience;
using Alcifra.Api.Certificates;
using Alcifra.Api.Controllers;
using Alcifra.Api.Documents;
using Alcifra.Api.Modules;
using Alcifra.Api.PasswordStores;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.LegalHolds;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace Alcifra.IntegrationTests;

public class LookupCacheReadPathTests(ITestOutputHelper output)
{
    private sealed class Scenario : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required DbContextOptions<AlcifraDbContext> Options { get; init; }
        public required Guid TenantId { get; init; }
        public required Guid UserId { get; init; }
        public required Guid FolderId { get; init; }
        public required Guid ChildId { get; init; }
        public required Guid TargetId { get; init; }

        public AlcifraDbContext NewContext(CurrentTenantAccessor tenant, RequestLookupCache? cache = null) =>
            new ConvertedContext(Options, tenant, lookupCache: cache ?? new RequestLookupCache());

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
        }
    }

    /// <summary>
    /// SQLite cannot order DateTimeOffset columns directly; this test-only model maps them to UTC ticks so the
    /// real controller queries (ordered by CreatedAt) can run unchanged against the in-memory test database.
    /// </summary>
    private sealed class ConvertedContext(
        DbContextOptions<AlcifraDbContext> options,
        ICurrentTenantAccessor tenantAccessor,
        RequestLookupCache? lookupCache = null)
        : AlcifraDbContext(options, tenantAccessor, lookupCache: lookupCache)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateTimeOffset))
                    {
                        property.SetValueConverter(new ValueConverter<DateTimeOffset, long>(
                            v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero)));
                    }
                    else if (property.ClrType == typeof(DateTimeOffset?))
                    {
                        property.SetValueConverter(new ValueConverter<DateTimeOffset?, long?>(
                            v => v == null ? null : v.Value.UtcTicks,
                            v => v == null ? null : new DateTimeOffset(v.Value, TimeSpan.Zero)));
                    }
                }
            }
        }
    }

    private static DbContextOptions<AlcifraDbContext> OptionsFor(SqliteConnection connection) =>
        new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new DatabaseCommandTimingInterceptor(
                new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.MaxValue),
                NullLogger.Instance))
            .Options;

    private static async Task<Scenario> SeedAsync()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = OptionsFor(connection);
        var tenantAccessor = new CurrentTenantAccessor();

        using (var setup = new ConvertedContext(options, tenantAccessor))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var folderId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var labelId = Guid.NewGuid();

        using (var seed = new ConvertedContext(options, tenantAccessor, lookupCache: new RequestLookupCache()))
        {
            tenantAccessor.TenantId = tenantId;
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Cache Tenant", CreatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();

            await new WellKnownMaskSeeder(seed, NullLogger<WellKnownMaskSeeder>.Instance)
                .EnsureWellKnownMasksAsync(tenantId);

            var folderMaskVersionId = await seed.MaskVersions
                .Where(v => v.MaskId == WellKnownMaskIds.Folder && v.IsCurrent)
                .Select(v => v.Id)
                .SingleAsync();

            seed.Users.Add(new User
            {
                Id = userId,
                TenantId = tenantId,
                Email = "reader@example.test",
                DisplayName = "Reader",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            seed.Groups.Add(new Group
            {
                Id = groupId,
                TenantId = tenantId,
                Name = "Readers",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            seed.GroupMemberships.Add(new GroupMembership { TenantId = tenantId, GroupId = groupId, UserId = userId });
            seed.SensitivityLabelDefinitions.Add(new SensitivityLabelDefinition
            {
                Id = labelId,
                TenantId = tenantId,
                Name = "Internal",
                Rank = 1,
                Color = "#123456",
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.Documents.AddRange(
                new Document
                {
                    Id = folderId,
                    TenantId = tenantId,
                    Name = "Folder",
                    MaskVersionId = folderMaskVersionId,
                    CreatedByUserId = userId,
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                new Document
                {
                    Id = childId,
                    TenantId = tenantId,
                    ParentId = folderId,
                    Name = "Child",
                    MaskVersionId = folderMaskVersionId,
                    SensitivityLabelId = labelId,
                    CreatedByUserId = userId,
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                new Document
                {
                    Id = targetId,
                    TenantId = tenantId,
                    Name = "Target",
                    MaskVersionId = folderMaskVersionId,
                    CreatedByUserId = userId,
                    CreatedAt = DateTimeOffset.UtcNow,
                });

            seed.AclEntries.Add(new Domain.Acl.AclEntry
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                DocumentId = folderId,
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
            seed.AclEntries.Add(new Domain.Acl.AclEntry
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                DocumentId = targetId,
                GroupId = groupId,
                CanSee = true,
                CanReadContent = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            seed.DocumentTags.AddRange(
                new DocumentTag
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    DocumentId = childId,
                    Tag = "tagged",
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                new DocumentTag
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    DocumentId = targetId,
                    Tag = "target-tagged",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            seed.DocumentReferences.Add(new DocumentReference
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ParentFolderId = folderId,
                TargetDocumentId = targetId,
                CreatedByUserId = userId,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        return new Scenario
        {
            Connection = connection,
            Options = options,
            TenantId = tenantId,
            UserId = userId,
            FolderId = folderId,
            ChildId = childId,
            TargetId = targetId,
        };
    }

    [Fact]
    public async Task Document_get_children_and_reference_listings_use_single_digit_db_commands()
    {
        await using var scenario = await SeedAsync();

        var counts = new Dictionary<string, int>();
        counts["document-get"] = await CountDocumentGetAsync(scenario);
        counts["children"] = await CountChildrenAsync(scenario);
        counts["references"] = await CountReferencesAsync(scenario);

        foreach (var (path, count) in counts)
        {
            output.WriteLine($"{path}: {count} DbCommands");
        }

        Assert.All(counts, pair => Assert.True(pair.Value <= 9, $"{pair.Key}: {pair.Value} DbCommands"));
    }

    [Fact]
    public async Task Sorted_children_listing_uses_single_digit_db_commands()
    {
        await using var scenario = await SeedAsync();
        var tenant = new CurrentTenantAccessor { TenantId = scenario.TenantId };
        var user = new CurrentUserAccessor { UserId = scenario.UserId };
        await using var db = scenario.NewContext(tenant);
        var (_, childrenController, _) = BuildControllers(db, tenant, user, scenario);

        using var trace = RequestPhaseTrace.BeginScope();
        var result = await childrenController.ListChildren(
            scenario.FolderId, null, null, null, "name", null, null, null, null, null, null, CancellationToken.None);

        var body = Assert.IsType<DocumentChildrenController.DocumentChildrenResource>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("Child", Assert.Single(body.Children).Name);
        output.WriteLine($"children sorted: {trace.Trace.DbCommands} DbCommands");
        Assert.True(trace.Trace.DbCommands <= 9, $"children sorted: {trace.Trace.DbCommands} DbCommands");
    }

    private static async Task<int> CountDocumentGetAsync(Scenario scenario)
    {
        var tenant = new CurrentTenantAccessor { TenantId = scenario.TenantId };
        var user = new CurrentUserAccessor { UserId = scenario.UserId };
        var cache = new RequestLookupCache();
        await using var db = scenario.NewContext(tenant, cache);
        var (controller, _, _) = BuildControllers(db, tenant, user, scenario);
        using var trace = RequestPhaseTrace.BeginScope();
        var result = await controller.Get(scenario.FolderId, null, CancellationToken.None);
        var body = Assert.IsType<DocumentsController.DocumentResource>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("Folder", body.Name);
        Assert.False(body.OnLegalHold);
        Assert.Null(body.CheckedOut);
        Assert.Null(body.Retention);
        Assert.True(body.CanCreateChildren);
        Assert.Contains(body.Links, link => link.Rel == "children");
        Assert.Contains(body.Links, link => link.Rel == "references");
        return trace.Trace.DbCommands;
    }

    private static async Task<int> CountChildrenAsync(Scenario scenario)
    {
        var tenant = new CurrentTenantAccessor { TenantId = scenario.TenantId };
        var user = new CurrentUserAccessor { UserId = scenario.UserId };
        var cache = new RequestLookupCache();
        await using var db = scenario.NewContext(tenant, cache);
        var (_, childrenController, _) = BuildControllers(db, tenant, user, scenario);
        using var trace = RequestPhaseTrace.BeginScope();
        var result = await childrenController.ListChildren(
            scenario.FolderId, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var body = Assert.IsType<DocumentChildrenController.DocumentChildrenResource>(Assert.IsType<OkObjectResult>(result).Value);
        var child = Assert.Single(body.Children);
        Assert.Equal(scenario.ChildId, child.Id);
        Assert.Equal("Child", child.Name);
        Assert.True(child.IsFolder);
        Assert.False(child.HasChildren);
        Assert.Equal(["tagged"], child.Tags);
        Assert.Equal("Internal", child.SensitivityLabelName);
        Assert.Equal("#123456", child.SensitivityLabelColor);
        Assert.Equal("Folder", child.DocumentType);
        Assert.Equal("Reader", child.CreatedBy);
        Assert.True(body.CanCreateChildren);
        return trace.Trace.DbCommands;
    }

    private static async Task<int> CountReferencesAsync(Scenario scenario)
    {
        var tenant = new CurrentTenantAccessor { TenantId = scenario.TenantId };
        var user = new CurrentUserAccessor { UserId = scenario.UserId };
        var cache = new RequestLookupCache();
        await using var db = scenario.NewContext(tenant, cache);
        var (_, _, referencesController) = BuildControllers(db, tenant, user, scenario);
        using var trace = RequestPhaseTrace.BeginScope();
        var result = await referencesController.List(scenario.FolderId, null, null, null, CancellationToken.None);
        var body = Assert.IsType<DocumentReferencesController.ReferenceListResource>(Assert.IsType<OkObjectResult>(result).Value);
        var reference = Assert.Single(body.References);
        Assert.Equal(scenario.TargetId, reference.Id);
        Assert.Equal("Target", reference.Name);
        Assert.True(reference.IsReference);
        Assert.True(reference.IsFolder);
        Assert.True(reference.HasReferences);
        Assert.False(reference.HasChildren);
        Assert.Null(reference.RealParentId);
        Assert.Equal(["target-tagged"], reference.Tags);
        Assert.Equal("Folder", reference.DocumentType);
        Assert.Equal("Reader", reference.CreatedBy);
        return trace.Trace.DbCommands;
    }

    private static (DocumentsController Documents, DocumentChildrenController Children, DocumentReferencesController References)
        BuildControllers(AlcifraDbContext db, CurrentTenantAccessor tenant, CurrentUserAccessor user, Scenario scenario)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var rights = new EffectiveRightsCalculator(db);
        var systemRights = new UserSystemRightsResolver(db);
        var legalHold = new LegalHoldService(db);
        var serviceAccount = new CurrentServiceAccountAccessor();
        var platformAdmin = new CurrentPlatformAdministratorAccessor();
        var access = new DocumentAccessService(db, rights, serviceAccount, user, systemRights, legalHold);
        var containment = new MaskContainmentProvider();
        var catalog = new StateMachineCatalog();
        var davKinds = new DavCollectionKindRegistry([]);
        var invocation = new TransitionInvocationRule(db, access, user);
        var links = new DocumentResourceLinks(db, access, user, systemRights, catalog, davKinds, invocation);
        var engine = new StateMachineEngine(db, catalog, null!, services);
        var machineStatuses = new MachineStatusEvaluator(db, catalog, engine);
        var moduleActions = new ModuleActionEvaluator(db, services);
        var moduleReports = new ModuleReportEvaluator(db, services);
        var readerCertificates = new ReaderCertificateSet(
            new ModuleReaderCertificates(db, services, NullLogger<ModuleReaderCertificates>.Instance),
            NullLogger<ReaderCertificateSet>.Instance);
        var audience = new ContentAudience(
            db, rights, readerCertificates, new PasswordStoreTree(db), user, NullLogger<ContentAudience>.Instance);
        var encryptedFor = new EncryptedForCaller(db, audience, null!, user);
        var clearance = new ClearanceScopeResolver(
            db, tenant, user, serviceAccount, platformAdmin, new ClearanceResolver(db));
        var urlFactory = new FixedUrlHelperFactory(new FixedUrlHelper());

        var summaryRows = new DocumentSummaryRowBuilder(
            db, access, containment, tenant, user, [], davKinds, encryptedFor, NullLogger<DocumentSummaryRowBuilder>.Instance);
        var documents = new DocumentsController(
            db, access, user, NoOpDocumentIndexQueue.Instance, NoOpAuditRecorder.Instance, legalHold, systemRights,
            tenant, null!, links, machineStatuses, moduleActions, moduleReports, null!, audience, null!, null!, summaryRows, null!);
        Attach(documents, urlFactory);

        var children = new DocumentChildrenController(
            db, access, clearance, tenant, containment, null!, summaryRows);
        Attach(children, urlFactory);

        var references = new DocumentReferencesController(
            db, tenant, containment, NoOpAuditRecorder.Instance, access, user, systemRights, null!);
        Attach(references, urlFactory);

        return (documents, children, references);
    }

    private static void Attach(ControllerBase controller, IUrlHelperFactory urlFactory)
    {
        var services = new ServiceCollection()
            .AddSingleton(urlFactory)
            .BuildServiceProvider();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = services },
            ActionDescriptor = new ControllerActionDescriptor(),
            RouteData = new RouteData(),
        };
    }

    private sealed class FixedUrlHelperFactory(IUrlHelper helper) : IUrlHelperFactory
    {
        public IUrlHelper GetUrlHelper(ActionContext context) => helper;
    }

    private sealed class FixedUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext => new();

        public string? Action(UrlActionContext actionContext) => "/test";

        public string? Content(string? contentPath) => contentPath;

        public string? Link(string? routeName, object? values) => "/test";

        public bool IsLocalUrl(string? url) => true;

        public string? RouteUrl(UrlRouteContext routeContext) => "/test";
    }
}
