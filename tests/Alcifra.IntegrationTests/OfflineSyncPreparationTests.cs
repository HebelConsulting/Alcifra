using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;

namespace Alcifra.IntegrationTests;

// The write-back preparation in both offline exports (ADR 1230): source, per-document tags and the caller's own
// capability snapshot. The lazy cache's export carries them in the open; a sealed export hides tags and capabilities
// in its sealed part; a cache copy keeps the same rows as the export.
public partial class RepositoryExporterTests
{
    private const string SyncApiRoot = "https://api.test";

    private static readonly EffectiveRights SyncAllRights = new(true, true, true, true, true, true, true, true, true);

    private static OfflineExportAudience SyncAudience(Guid userId, IReadOnlyDictionary<Guid, EffectiveRights> rights,
        Func<byte[], byte[]>? seal = null) =>
        new(userId, (ids, _) => Task.FromResult<IReadOnlyDictionary<Guid, EffectiveRights>>(
                ids.Distinct().ToDictionary(id => id, id => rights.GetValueOrDefault(id) ?? NothingRights)),
            Seal: seal, ApiRoot: SyncApiRoot);

    private static readonly EffectiveRights NothingRights = new(false, false, false, false, false, false, false, false, false);

    private async Task<byte[]> SyncOfflineExportAsync(SqliteConnection connection, FakeStorage storage, Guid rootId,
        OfflineExportAudience audience)
    {
        using var context = CreateContext(connection);
        var output = new MemoryStream();
        await new RepositoryExporter(context, storage).ExportAsync(rootId,
            new RepositoryExportFilters(null, null, null, null, ExportVersionSelection.CurrentForCaller, null),
            includePermissions: false, output, audience, CancellationToken.None);
        return output.ToArray();
    }

    [Fact]
    public async Task An_offline_export_carries_source_tags_and_the_callers_capability_snapshot()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection)) await setup.Database.EnsureCreatedAsync();
        var storage = new FakeStorage();
        var seed = await SeedAsync(connection, storage, new DateOnly(2025, 1, 1));
        var rights = new Dictionary<Guid, EffectiveRights>
        {
            [seed.RepoId] = SyncAllRights,
            [seed.FolderId] = SyncAllRights,
            [seed.DocAId] = SyncAllRights,
            [seed.DocBId] = new EffectiveRights(true, true, false, false, false, false, false, false, false),
        };

        var entries = await ReadArchiveAsync(await SyncOfflineExportAsync(connection, storage, seed.RepoId,
            SyncAudience(Guid.NewGuid(), rights)));

        var source = JsonDocument.Parse(entries["sync/source.json"]).RootElement;
        Assert.Equal(SyncApiRoot, source.GetProperty("apiRoot").GetString());
        Assert.Equal(_tenantId, source.GetProperty("tenantId").GetGuid());
        Assert.True(source.TryGetProperty("exportedAt", out _));
        Assert.Equal(string.Empty, entries["sync/journal.jsonl"]);

        var tags = JsonLines(entries, "sync/tags.jsonl").ToDictionary(r => r.GetProperty("documentId").GetGuid());
        Assert.Equal(new[] { seed.RepoId, seed.FolderId, seed.DocAId, seed.DocBId }.OrderBy(id => id), tags.Keys.OrderBy(id => id));
        var docATag = tags[seed.DocAId];
        Guid docAToken;
        using (var context = CreateContext(connection))
        {
            docAToken = await context.Documents.Where(d => d.Id == seed.DocAId).Select(d => d.ConcurrencyToken).SingleAsync();
        }

        Assert.Equal($"\"{docAToken}\"", docATag.GetProperty("etag").GetString());
        Assert.Equal(seed.V2Id, docATag.GetProperty("currentVersionId").GetGuid());
        var version = Assert.Single(docATag.GetProperty("versions").EnumerateArray().ToList());
        Assert.Equal(seed.V2Id, version.GetProperty("id").GetGuid());
        Assert.Equal(2, version.GetProperty("versionNumber").GetInt32());
        Assert.Equal(seed.V2Sha, version.GetProperty("sha256").GetString());
        Assert.Equal(0, tags[seed.FolderId].GetProperty("versions").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, tags[seed.FolderId].GetProperty("currentVersionId").ValueKind);

        var capabilities = JsonLines(entries, "sync/capabilities.jsonl").ToDictionary(r => r.GetProperty("documentId").GetGuid());
        var docA = capabilities[seed.DocAId];
        Assert.True(docA.GetProperty("canSee").GetBoolean());
        Assert.True(docA.GetProperty("canReadContent").GetBoolean());
        Assert.True(docA.GetProperty("canEditContent").GetBoolean());
        Assert.True(docA.GetProperty("canEditIndexData").GetBoolean());
        Assert.True(docA.GetProperty("canAnnotate").GetBoolean());
        Assert.True(docA.GetProperty("canDelete").GetBoolean());
        Assert.True(docA.GetProperty("canMove").GetBoolean());
        Assert.True(docA.GetProperty("canManagePermissions").GetBoolean());
        Assert.True(capabilities[seed.FolderId].GetProperty("canCreateChildren").GetBoolean());
        var docB = capabilities[seed.DocBId];
        Assert.True(docB.GetProperty("canReadContent").GetBoolean());
        Assert.False(docB.GetProperty("canEditContent").GetBoolean());
        Assert.False(docB.GetProperty("canEditIndexData").GetBoolean());
        Assert.False(docB.GetProperty("canDelete").GetBoolean());
        Assert.False(docB.GetProperty("canMove").GetBoolean());
        Assert.False(docB.GetProperty("canAnnotate").GetBoolean());
    }

    [Fact]
    public async Task A_sealed_offline_export_hides_tags_and_capabilities_in_its_sealed_part()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection)) await setup.Database.EnsureCreatedAsync();
        var storage = new FakeStorage();
        var seed = await SeedAsync(connection, storage, new DateOnly(2025, 1, 1));
        var rights = new Dictionary<Guid, EffectiveRights>
        {
            [seed.RepoId] = SyncAllRights,
            [seed.FolderId] = SyncAllRights,
            [seed.DocAId] = SyncAllRights,
            [seed.DocBId] = SyncAllRights,
        };
        static byte[] FakeSeal(byte[] bytes) => Encoding.UTF8.GetBytes("SEALED:" + Convert.ToBase64String(bytes));

        var entries = await ReadArchiveAsync(await SyncOfflineExportAsync(connection, storage, seed.RepoId,
            SyncAudience(Guid.NewGuid(), rights, FakeSeal)));

        Assert.True(entries.ContainsKey("sync/source.json"));
        Assert.Equal(string.Empty, entries["sync/journal.jsonl"]);
        Assert.False(entries.ContainsKey("sync/tags.jsonl"));
        Assert.False(entries.ContainsKey("sync/capabilities.jsonl"));
        var sealedPart = entries["tree/sealed.p7m"];
        Assert.StartsWith("SEALED:", sealedPart, StringComparison.Ordinal);
        using var opened = JsonDocument.Parse(Convert.FromBase64String(sealedPart["SEALED:".Length..]));
        var files = opened.RootElement;
        Assert.True(files.TryGetProperty("sync/tags.jsonl", out var tags));
        Assert.True(files.TryGetProperty("sync/capabilities.jsonl", out var capabilities));
        Assert.Contains(seed.DocAId.ToString(), tags.GetString()!, StringComparison.Ordinal);
        Assert.Contains("\"canEditContent\":true", capabilities.GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_copy_merged_from_an_offline_export_keeps_the_same_tag_and_capability_rows()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection)) await setup.Database.EnsureCreatedAsync();
        var storage = new FakeStorage();
        var seed = await SeedAsync(connection, storage, new DateOnly(2025, 1, 1));
        var rights = new Dictionary<Guid, EffectiveRights>
        {
            [seed.RepoId] = SyncAllRights,
            [seed.FolderId] = SyncAllRights,
            [seed.DocAId] = SyncAllRights,
            [seed.DocBId] = new EffectiveRights(true, true, false, false, false, false, false, false, false),
        };
        var export = new ZipArchiveStorage(await SyncOfflineExportAsync(connection, storage, seed.RepoId,
            SyncAudience(Guid.NewGuid(), rights)));

        var directory = Directory.CreateTempSubdirectory("offline-sync-copy-").FullName;
        try
        {
            var copy = await CopyAsync(directory);
            await copy.MergeAsync(export);
            copy.Flush();
            var kept = new DirectoryArchiveStorage(directory);

            Assert.Equal(await RowsAsync(export, SyncMetadata.TagsPath), await RowsAsync(kept, SyncMetadata.TagsPath));
            Assert.Equal(await RowsAsync(export, SyncMetadata.CapabilitiesPath), await RowsAsync(kept, SyncMetadata.CapabilitiesPath));
            var sourceBefore = JsonNode.Parse((await export.ReadAsync(SyncMetadata.SourcePath))!)!.ToJsonString();
            var sourceAfter = JsonNode.Parse((await kept.ReadAsync(SyncMetadata.SourcePath))!)!.ToJsonString();
            Assert.Equal(sourceBefore, sourceAfter);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
