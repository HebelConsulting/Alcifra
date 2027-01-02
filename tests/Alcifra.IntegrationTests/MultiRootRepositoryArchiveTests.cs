using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.IntegrationTests;

// A multi-root export (#3155): one archive carrying several repositories (or folders) — the Save archive shape,
// now importable. Every top-most root becomes its own repository (or a child of the target folder), and an anchor
// nested inside another anchor stays part of the outer subtree.
public class MultiRootRepositoryArchiveTests
{
    private static AlcifraDbContext Ctx(SqliteConnection c, CurrentTenantAccessor a) =>
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(c).Options, a);

    private static RepositoryImporter Importer(AlcifraDbContext db, InMemoryObjectStorage storage, CurrentTenantAccessor accessor) =>
        new(db, storage, accessor,
            new WellKnownMaskSeeder(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<WellKnownMaskSeeder>.Instance),
            new Alcifra.Infrastructure.Storage.StorageQuotaService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<Alcifra.Infrastructure.Storage.StorageQuotaService>.Instance),
            NoOpDocumentIndexQueue.Instance, NoOpSearchablePdfQueue.Instance,
            new PersonalRepositoryProvisioner(db, NoOpAuditRecorder.Instance),
            new PersonalMailboxProvisioner(db, new PersonalRepositoryProvisioner(db, NoOpAuditRecorder.Instance)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RepositoryImporter>.Instance);

    private sealed record Seeded(Guid RootA, Guid FolderA, Guid DocA, Guid RootB, Guid DocB);

    private static async Task<Seeded> SeedTenantAsync(SqliteConnection connection, CurrentTenantAccessor accessor, Guid tenantId, InMemoryObjectStorage storage, string prefix)
    {
        accessor.TenantId = tenantId;
        using var db = Ctx(connection, accessor);
        db.Tenants.Add(new Tenant { Id = tenantId, Name = prefix, CreatedAt = DateTimeOffset.UtcNow });
        var userId = Guid.NewGuid();
        db.Users.Add(new User { Id = userId, TenantId = tenantId, Email = $"{prefix.ToLowerInvariant()}@multi.test", DisplayName = prefix, CreatedAt = DateTimeOffset.UtcNow });
        var rootA = new Document { Id = Guid.NewGuid(), TenantId = tenantId, Name = $"{prefix} A", CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow };
        var folderA = new Document { Id = Guid.NewGuid(), TenantId = tenantId, ParentId = rootA.Id, Name = "Folder A", CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow };
        var docA = new Document { Id = Guid.NewGuid(), TenantId = tenantId, ParentId = folderA.Id, Name = "Doc A", CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow };
        var rootB = new Document { Id = Guid.NewGuid(), TenantId = tenantId, Name = $"{prefix} B", CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow };
        var docB = new Document { Id = Guid.NewGuid(), TenantId = tenantId, ParentId = rootB.Id, Name = "Doc B", CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow };
        db.AddRange(rootA, folderA, docA, rootB, docB);
        var bytesA = Encoding.UTF8.GetBytes($"{prefix}-a-{Guid.NewGuid():N}");
        var bytesB = Encoding.UTF8.GetBytes($"{prefix}-b-{Guid.NewGuid():N}");
        var keyA = $"{prefix}/a.bin";
        var keyB = $"{prefix}/b.bin";
        storage.Objects[keyA] = bytesA;
        storage.Objects[keyB] = bytesB;
        db.DocumentVersions.Add(new DocumentVersion { Id = Guid.NewGuid(), TenantId = tenantId, DocumentId = docA.Id, Status = DocumentVersionStatus.Confirmed, VersionNumber = 1, Sha256Hash = Convert.ToHexString(SHA256.HashData(bytesA)), ObjectKey = keyA, DocumentDate = new DateOnly(2025, 2, 3), CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow });
        db.DocumentVersions.Add(new DocumentVersion { Id = Guid.NewGuid(), TenantId = tenantId, DocumentId = docB.Id, Status = DocumentVersionStatus.Confirmed, VersionNumber = 1, Sha256Hash = Convert.ToHexString(SHA256.HashData(bytesB)), ObjectKey = keyB, DocumentDate = new DateOnly(2025, 2, 4), CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return new Seeded(rootA.Id, folderA.Id, docA.Id, rootB.Id, docB.Id);
    }

    private static async Task<byte[]> ExportAsync(SqliteConnection connection, CurrentTenantAccessor accessor, InMemoryObjectStorage storage, Guid tenantId, params Guid[] roots)
    {
        accessor.TenantId = tenantId;
        using var db = Ctx(connection, accessor);
        var zip = new MemoryStream();
        await new RepositoryExporter(db, storage).ExportAsync(roots,
            new RepositoryExportFilters(null, null, null, null, ExportVersionSelection.All, null),
            includePermissions: false, zip, audience: null, CancellationToken.None);
        return zip.ToArray();
    }

    [Fact]
    public async Task Several_roots_import_as_separate_repositories_or_under_the_target_folder()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var tenantC = Guid.NewGuid();
        var storage = new InMemoryObjectStorage();
        accessor.TenantId = tenantA;
        using (var tenants = Ctx(connection, accessor))
        {
            tenants.Tenants.AddRange(
                new Tenant { Id = tenantB, Name = "B", CreatedAt = DateTimeOffset.UtcNow },
                new Tenant { Id = tenantC, Name = "C", CreatedAt = DateTimeOffset.UtcNow });
            await tenants.SaveChangesAsync();
        }
        var seeded = await SeedTenantAsync(connection, accessor, tenantA, storage, "A");

        var zip = await ExportAsync(connection, accessor, storage, tenantA, seeded.RootA, seeded.RootB);

        // As new repositories: one repository per top-most root.
        accessor.TenantId = tenantB;
        RepositoryImporter.ImportResult asRepositories;
        using (var db = Ctx(connection, accessor))
        {
            asRepositories = await Importer(db, storage, accessor).ImportAsync(
                new MemoryStream(zip), targetFolderId: null, updateExisting: false, includePermissions: false,
                merge: false, LeafMergeMode.Rename, CancellationToken.None);
        }

        Assert.Equal(2, asRepositories.Roots!.Count);
        Assert.Equal("A A", asRepositories.RootName);
        using (var db = Ctx(connection, accessor))
        {
            var roots = await db.Documents.Where(d => asRepositories.Roots!.Select(r => r.DocumentId).Contains(d.Id)).ToListAsync();
            Assert.Equal(2, roots.Count);
            Assert.All(roots, r => Assert.Null(r.ParentId));
            Assert.Equal(["A A", "A B"], roots.Select(r => r.Name).OrderBy(n => n).ToArray());
            Assert.Equal(5, await db.Documents.CountAsync());
            Assert.Equal(2, await db.DocumentVersions.CountAsync());
        }

        // Under a target folder: both roots are grafted beneath it.
        Guid targetId;
        accessor.TenantId = tenantC;
        using (var db = Ctx(connection, accessor))
        {
            var userId = Guid.NewGuid();
            db.Users.Add(new User { Id = userId, TenantId = tenantC, Email = "c@multi.test", DisplayName = "C", CreatedAt = DateTimeOffset.UtcNow });
            var repo = new Document { Id = Guid.NewGuid(), TenantId = tenantC, Name = "C repo", CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow };
            targetId = Guid.NewGuid();
            db.AddRange(repo, new Document { Id = targetId, TenantId = tenantC, ParentId = repo.Id, Name = "Target", CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        RepositoryImporter.ImportResult grafted;
        using (var db = Ctx(connection, accessor))
        {
            grafted = await Importer(db, storage, accessor).ImportAsync(
                new MemoryStream(zip), targetFolderId: targetId, updateExisting: false, includePermissions: false,
                merge: false, LeafMergeMode.Rename, CancellationToken.None);
        }

        Assert.Equal(2, grafted.Roots!.Count);
        using (var db = Ctx(connection, accessor))
        {
            var roots = await db.Documents.Where(d => grafted.Roots!.Select(r => r.DocumentId).Contains(d.Id)).ToListAsync();
            Assert.Equal(2, roots.Count);
            Assert.All(roots, r => Assert.Equal(targetId, r.ParentId));
        }
    }

    [Fact]
    public async Task An_anchor_nested_in_another_anchor_stays_in_the_outer_subtree()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var storage = new InMemoryObjectStorage();
        accessor.TenantId = tenantA;
        using (var tenants = Ctx(connection, accessor))
        {
            tenants.Tenants.Add(new Tenant { Id = tenantB, Name = "B", CreatedAt = DateTimeOffset.UtcNow });
            await tenants.SaveChangesAsync();
        }
        var seeded = await SeedTenantAsync(connection, accessor, tenantA, storage, "N");

        var zip = await ExportAsync(connection, accessor, storage, tenantA, seeded.RootA, seeded.FolderA);

        accessor.TenantId = tenantB;
        RepositoryImporter.ImportResult result;
        using (var db = Ctx(connection, accessor))
        {
            result = await Importer(db, storage, accessor).ImportAsync(
                new MemoryStream(zip), targetFolderId: null, updateExisting: false, includePermissions: false,
                merge: false, LeafMergeMode.Rename, CancellationToken.None);
        }

        Assert.Single(result.Roots!);
        using (var db = Ctx(connection, accessor))
        {
            var root = await db.Documents.SingleAsync(d => d.Id == result.RootDocumentId);
            Assert.Null(root.ParentId);
            var folder = await db.Documents.SingleAsync(d => d.Name == "Folder A");
            Assert.Equal(root.Id, folder.ParentId);
            Assert.Equal(3, await db.Documents.CountAsync());
        }
    }
}
