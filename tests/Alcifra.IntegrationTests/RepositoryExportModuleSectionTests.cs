using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Api.Documents;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Modules;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.IntegrationTests;

// ABI 2.6 (#2646): a module's sections travel in the caller's OFFLINE export, streamed one entry at a time through
// the writer the core hands it; the archive RECORDS each section — including one that failed — because the record is
// what the read path and an operator lean on. A plain repository export never asks a module at all.
public class RepositoryExportModuleSectionTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private static readonly Guid CallerId = Guid.NewGuid();

    private AlcifraDbContext Ctx(SqliteConnection c, CurrentTenantAccessor a) =>
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(c).Options, a);

    private async Task<Guid> SeedAsync(SqliteConnection c, CurrentTenantAccessor a, InMemoryObjectStorage storage, IIndustryModule? activeModule = null)
    {
        a.TenantId = _tenantId;
        using var db = Ctx(c, a);
        db.Tenants.Add(new Tenant { Id = _tenantId, Name = "T", CreatedAt = DateTimeOffset.UtcNow });
        var user = new User { Id = CallerId, TenantId = _tenantId, Email = "anna@t.test", DisplayName = "Anna", CreatedAt = DateTimeOffset.UtcNow };
        db.Users.Add(user);
        var mask = new Mask { Id = Guid.NewGuid(), TenantId = _tenantId, CreatedAt = DateTimeOffset.UtcNow };
        var maskVersion = new MaskVersion { Id = Guid.NewGuid(), TenantId = _tenantId, MaskId = mask.Id, Name = "Doc", CreatedAt = DateTimeOffset.UtcNow };
        db.Masks.Add(mask);
        db.MaskVersions.Add(maskVersion);
        if (activeModule is not null)
        {
            // Licence-free activation (SupportContractEndDate null) is active forever — the module hook runs.
            db.ModuleActivations.Add(new ModuleActivation { Id = Guid.NewGuid(), TenantId = _tenantId, ModuleId = activeModule.ModuleId, SupportContractEndDate = null });
        }

        await db.SaveChangesAsync();

        var repo = new Document { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Repo", BreaksInheritance = true, MaskVersionId = maskVersion.Id, CreatedByUserId = user.Id, CreatedAt = DateTimeOffset.UtcNow };
        db.Documents.Add(repo);
        await db.SaveChangesAsync();

        var doc = new Document { Id = Guid.NewGuid(), TenantId = _tenantId, ParentId = repo.Id, Name = "Kept", MaskVersionId = maskVersion.Id, CreatedByUserId = user.Id, CreatedAt = DateTimeOffset.UtcNow };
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
        return repo.Id;
    }

    private async Task<ZipArchive> ExportAsync(
        SqliteConnection c, CurrentTenantAccessor a, InMemoryObjectStorage storage, Guid repoId,
        IIndustryModule? loadedModule, bool offline, Func<byte[], byte[]>? seal = null)
    {
        var services = new ServiceCollection();
        if (loadedModule is not null)
        {
            services.AddSingleton<IReadOnlyList<ModuleLoader.LoadedModule>>(
                [new ModuleLoader.LoadedModule(loadedModule, "test-module.dll")]);
        }

        using var provider = services.BuildServiceProvider();
        using var db = Ctx(c, a);
        var source = loadedModule is null ? null : new ModuleOfflineSectionSource(db, provider, NullLogger<ModuleOfflineSectionSource>.Instance);
        var exporter = new RepositoryExporter(db, storage, null, source);
        var stream = new MemoryStream();
        OfflineExportAudience? audience = offline
            ? new OfflineExportAudience(CallerId, (_, _) => Task.FromResult<IReadOnlyDictionary<Guid, Alcifra.Application.Abstractions.EffectiveRights>>(new Dictionary<Guid, Alcifra.Application.Abstractions.EffectiveRights>()), Seal: seal)
            : null;
        await exporter.ExportAsync(
            [repoId],
            new RepositoryExportFilters(null, null, null, null, ExportVersionSelection.All, null),
            includePermissions: false, stream, audience, CancellationToken.None);
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }

    private static async Task<string?> ReadEntryAsync(ZipArchive zip, string path)
    {
        if (zip.GetEntry(path) is not { } entry)
        {
            return null;
        }

        using var reader = new StreamReader(entry.Open());
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task An_offline_export_carries_the_modules_sections_and_records_them()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();
        var storage = new InMemoryObjectStorage();

        var module = new SectionModule("conversations", writer =>
        {
            using var entry = writer.BeginEntryAsync("c1/transcript.p7m", CancellationToken.None).GetAwaiter().GetResult();
            var payload = Encoding.UTF8.GetBytes("sealed transcript of c1");
            entry.Write(payload);
        });
        var repo = await SeedAsync(connection, accessor, storage, module);

        using var zip = await ExportAsync(connection, accessor, storage, repo, module, offline: true);

        Assert.Equal("sealed transcript of c1", await ReadEntryAsync(zip, "messages/c1/transcript.p7m"));
        var sections = await ReadEntryAsync(zip, "tree/module-sections.jsonl");
        Assert.NotNull(sections);
        var row = JsonDocument.Parse(sections!).RootElement;
        Assert.Equal("conversations", row.GetProperty("moduleId").GetString());
        Assert.Equal("messages/", row.GetProperty("pathPrefix").GetString());
        Assert.Equal(1, row.GetProperty("entries").GetInt32());
        Assert.Equal((long)"sealed transcript of c1"u8.Length, row.GetProperty("bytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("failed").ValueKind);
    }

    [Fact]
    public async Task On_a_tenant_that_seals_index_data_and_chat_every_section_entry_is_enveloped()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();
        var storage = new InMemoryObjectStorage();
        var module = new SectionModule("conversations", writer =>
        {
            using var entry = writer.BeginEntryAsync("c1/index.jsonl", CancellationToken.None).GetAwaiter().GetResult();
            entry.Write(Encoding.UTF8.GetBytes("plaintext conversation name"));
        });
        var repo = await SeedAsync(connection, accessor, storage, module);

        using var zip = await ExportAsync(connection, accessor, storage, repo, module, offline: true,
            seal: bytes => Encoding.UTF8.GetBytes("ENVELOPE:" + Convert.ToBase64String(bytes)));

        var carried = (await ReadEntryAsync(zip, "messages/c1/index.jsonl"))!;
        Assert.StartsWith("ENVELOPE:", carried, StringComparison.Ordinal);
        Assert.DoesNotContain("plaintext conversation name", carried, StringComparison.Ordinal);
        var row = JsonDocument.Parse((await ReadEntryAsync(zip, "tree/module-sections.jsonl"))!).RootElement;
        Assert.True(row.GetProperty("sealed").GetBoolean());
        Assert.Equal(1, row.GetProperty("entries").GetInt32());
    }

    [Fact]
    public async Task A_module_that_fails_to_declare_is_recorded_not_silent()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();
        var storage = new InMemoryObjectStorage();

        var module = new SectionModule("conversations", writer: null, throwOnDeclare: true);
        var repo = await SeedAsync(connection, accessor, storage, module);

        using var zip = await ExportAsync(connection, accessor, storage, repo, module, offline: true);

        var row = JsonDocument.Parse((await ReadEntryAsync(zip, "tree/module-sections.jsonl"))!).RootElement;
        Assert.Equal("conversations", row.GetProperty("moduleId").GetString());
        Assert.Equal("InvalidOperationException", row.GetProperty("failed").GetString());
        Assert.Equal(0, row.GetProperty("entries").GetInt32());
    }

    [Fact]
    public async Task A_plain_repository_export_never_asks_a_module()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();
        var storage = new InMemoryObjectStorage();

        var module = new SectionModule("conversations", writer =>
        {
            using var entry = writer.BeginEntryAsync("c1/transcript.p7m", CancellationToken.None).GetAwaiter().GetResult();
            entry.Write("should not exist"u8);
        });
        var repo = await SeedAsync(connection, accessor, storage, module);

        using var zip = await ExportAsync(connection, accessor, storage, repo, module, offline: false);

        Assert.Null(zip.GetEntry("messages/c1/transcript.p7m"));
        Assert.Null(zip.GetEntry("tree/module-sections.jsonl"));
    }

    /// <summary>A module with one section (or a declaration that throws); the rest of the ABI stays default.</summary>
    private sealed class SectionModule(string moduleId, Action<IModuleOfflineSectionWriter>? writer, bool throwOnDeclare = false) : IIndustryModule
    {
        public string ModuleId => moduleId;

        public string DisplayName => moduleId;

        public int AbiMajorVersion => ModuleAbiVersion.Major;

        public string LicenseVerifyKeyPem => string.Empty;

        public IReadOnlyList<ModuleMaskSeed> Masks => [];

        public IReadOnlyList<ModuleReadModelSet> ReadModels => [];

        public void ConfigureServices(IServiceCollection services)
        {
        }

        public Func<OfflineExportSectionContext, Task<IReadOnlyList<ModuleOfflineSection>>>? OfflineExportSections =>
            _ => throwOnDeclare
                ? throw new InvalidOperationException("declaration failed")
                : Task.FromResult<IReadOnlyList<ModuleOfflineSection>>(
                    writer is null ? [] : [new ModuleOfflineSection("messages/", (w, _) => { writer(w); return Task.CompletedTask; })]);
    }
}
