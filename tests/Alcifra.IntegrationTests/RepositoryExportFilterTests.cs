using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.IntegrationTests;

// The shared filter REFINES the export walk (#2633): the same subtree, the same folder skeleton, only the documents
// whose candidate version matches — through the real RepositoryExporter on SQLite, not the matcher alone. The filter
// arrives as the canonical text (what the dialogs and `alcifra` send) and is parsed by the shared grammar.
public class RepositoryExportFilterTests
{
    private readonly Guid _tenantId = Guid.NewGuid();

    private AlcifraDbContext Ctx(SqliteConnection c, CurrentTenantAccessor a) =>
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(c).Options, a);

    private async Task<(Guid Repo, Guid Keep, Guid Drop)> SeedAsync(SqliteConnection c, CurrentTenantAccessor a, InMemoryObjectStorage storage)
    {
        a.TenantId = _tenantId;
        using var db = Ctx(c, a);
        db.Tenants.Add(new Tenant { Id = _tenantId, Name = "T", CreatedAt = DateTimeOffset.UtcNow });
        var user = new User { Id = Guid.NewGuid(), TenantId = _tenantId, Email = "anna@t.test", DisplayName = "Anna", CreatedAt = DateTimeOffset.UtcNow };
        db.Users.Add(user);
        var mask = new Mask { Id = Guid.NewGuid(), TenantId = _tenantId, CreatedAt = DateTimeOffset.UtcNow };
        var maskVersion = new MaskVersion { Id = Guid.NewGuid(), TenantId = _tenantId, MaskId = mask.Id, Name = "Doc", CreatedAt = DateTimeOffset.UtcNow };
        db.Masks.Add(mask);
        db.MaskVersions.Add(maskVersion);
        await db.SaveChangesAsync();

        var repo = new Document { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Repo", BreaksInheritance = true, MaskVersionId = maskVersion.Id, CreatedByUserId = user.Id, CreatedAt = DateTimeOffset.UtcNow };
        db.Documents.Add(repo);
        await db.SaveChangesAsync();

        async Task<Guid> FileAsync(string name)
        {
            var doc = new Document { Id = Guid.NewGuid(), TenantId = _tenantId, ParentId = repo.Id, Name = name, MaskVersionId = maskVersion.Id, CreatedByUserId = user.Id, CreatedAt = DateTimeOffset.UtcNow };
            var key = $"tenants/{_tenantId}/2024/{Guid.NewGuid()}/content.txt";
            var version = new DocumentVersion
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                DocumentId = doc.Id,
                VersionNumber = 1,
                Status = DocumentVersionStatus.Confirmed,
                ObjectKey = key,
                Sha256Hash = "x",
                SizeBytes = 5,
                DocumentDate = new DateOnly(2024, 6, 1),
                CreatedByUserId = user.Id,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            doc.CurrentVersionId = version.Id;
            db.Documents.Add(doc);
            db.DocumentVersions.Add(version);
            storage.Objects[key] = "hello"u8.ToArray();
            await db.SaveChangesAsync();
            return doc.Id;
        }

        var keep = await FileAsync("Keep me");
        var drop = await FileAsync("Drop me");
        return (repo.Id, keep, drop);
    }

    private async Task<(HashSet<Guid> Documents, List<Guid> Versions, Dictionary<Guid, long?> FileSizes)> ExportAsync(
        SqliteConnection c, CurrentTenantAccessor a, InMemoryObjectStorage storage, Guid repoId, string? filterText)
    {
        DocumentFilterNode? tree = null;
        if (filterText is not null)
        {
            Assert.True(DocumentFilterText.TryParse(filterText, out tree, out var problem), problem);
        }

        var zipStream = new MemoryStream();
        using (var db = Ctx(c, a))
        {
            await new RepositoryExporter(db, storage).ExportAsync(
                repoId,
                new RepositoryExportFilters(null, null, null, null, ExportVersionSelection.All, null) { Filter = tree },
                includePermissions: false, zipStream, CancellationToken.None);
        }

        zipStream.Position = 0;
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        HashSet<Guid> documents = [];
        var versions = new List<Guid>();
        var fileSizes = new Dictionary<Guid, long?>();
        if (zip.GetEntry("tree/documents.jsonl") is { } docs)
        {
            using var reader = new StreamReader(docs.Open());
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                var row = JsonDocument.Parse(line).RootElement;
                var id = row.GetProperty("id").GetGuid();
                documents.Add(id);
                // The CURRENT version's size (#2706), recorded beside versionCount so the offline filter answers
                // what the server would; null for a document without a version (the folder skeleton).
                fileSizes[id] = row.TryGetProperty("fileSize", out var size) && size.ValueKind == JsonValueKind.Number
                    && size.TryGetInt64(out var bytes)
                    ? bytes
                    : null;
            }
        }

        if (zip.GetEntry("tree/versions.jsonl") is { } versionRows)
        {
            using var reader = new StreamReader(versionRows.Open());
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                versions.Add(JsonDocument.Parse(line).RootElement.GetProperty("id").GetGuid());
            }
        }

        return (documents, versions, fileSizes);
    }

    [Fact]
    public async Task A_filter_keeps_the_matching_documents_and_the_folder_skeleton()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();
        var storage = new InMemoryObjectStorage();
        var (repo, keep, drop) = await SeedAsync(connection, accessor, storage);

        var (documents, versions, _) = await ExportAsync(connection, accessor, storage, repo, "name ~ \"keep*\"");

        Assert.Contains(keep, documents);
        Assert.Contains(repo, documents);          // the skeleton stays
        Assert.DoesNotContain(drop, documents);    // the refinement applies inside the subtree
        Assert.Single(versions);
    }

    [Fact]
    public async Task Without_a_filter_everything_travels()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();
        var storage = new InMemoryObjectStorage();
        var (repo, keep, drop) = await SeedAsync(connection, accessor, storage);

        var (documents, versions, _) = await ExportAsync(connection, accessor, storage, repo, filterText: null);

        Assert.Contains(keep, documents);
        Assert.Contains(drop, documents);
        Assert.Equal(2, versions.Count);
    }

    // versionFileSize (#2706) through the REAL walk: the filter reads the current version's size (both documents are
    // 5 bytes), and the archive RECORDS the server's number beside versionCount so an offline copy answers the same.
    [Fact]
    public async Task A_file_size_filter_and_the_archives_own_file_size_agree()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();
        var storage = new InMemoryObjectStorage();
        var (repo, keep, drop) = await SeedAsync(connection, accessor, storage);

        var (matches, _, sizes) = await ExportAsync(connection, accessor, storage, repo, "versionFileSize = 5 B");
        Assert.Contains(keep, matches);
        Assert.Contains(drop, matches);
        Assert.Equal(5, sizes[keep]);
        Assert.Null(sizes[repo]);   // the skeleton folder has no version

        var (tooBig, _, _) = await ExportAsync(connection, accessor, storage, repo, "versionFileSize > 1 KB");
        Assert.DoesNotContain(keep, tooBig);
        Assert.DoesNotContain(drop, tooBig);
    }
}
