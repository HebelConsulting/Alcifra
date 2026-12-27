using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Alcifra.Api.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;

namespace Alcifra.IntegrationTests;

// Preview sidecars in the phone's offline export (#2785, ADR 1205): rendered at export time where the displayed pages
// differ from the content, stored content-addressed beside it, and — on a tenant that refuses plaintext doors —
// enveloped one page at a time to the caller's certificates. A copy merged from such an export keeps them and frees
// them with the document they belong to.
public partial class RepositoryExporterTests
{
    // Stands in for RenditionService: the objects it is configured for display as the listed renditions, everything
    // else as itself (the content is the preview).
    private sealed class RenditionMap : IDocumentPreviewService
    {
        private readonly Dictionary<string, IReadOnlyList<string>> _displayed;

        public RenditionMap(params (string ObjectKey, string[] Displayed)[] map) =>
            _displayed = map.ToDictionary(m => m.ObjectKey, m => (IReadOnlyList<string>)m.Displayed);

        public Task<IReadOnlyList<string>> GetDisplayObjectKeysAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(_displayed.TryGetValue(objectKey, out var displayed) ? displayed : [objectKey]);

        public Task<DocumentPreview?> GetPreviewUrlAsync(string objectKey, TimeSpan expiry, string? fileName = null, CancellationToken cancellationToken = default, bool sourceMayHaveChanged = false) =>
            throw new NotSupportedException();

        public Task WarmPreviewAsync(string objectKey, string? fileName = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GetDisplayObjectKeyAsync(string objectKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PreviewPages?> GetPreviewPagesAsync(string objectKey, TimeSpan expiry, string? fileName = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static readonly EffectiveRights AllRights = new(true, true, true, true, true, true, true, true, true);

    private static OfflineExportAudience Audience(
        Func<string, string, CancellationToken, Task<byte[]>>? envelopeObject = null, bool includePreviews = true) =>
        new(Guid.NewGuid(),
            (ids, _) => Task.FromResult<IReadOnlyDictionary<Guid, EffectiveRights>>(ids.Distinct().ToDictionary(id => id, _ => AllRights)),
            EnvelopeObject: envelopeObject,
            IncludePreviews: includePreviews);

    private static async Task<Dictionary<string, byte[]>> ZipEntriesAsync(byte[] zip)
    {
        var entries = new Dictionary<string, byte[]>();
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var stream = new MemoryStream();
            await entry.Open().CopyToAsync(stream);
            entries[entry.FullName] = stream.ToArray();
        }

        return entries;
    }

    private static List<JsonElement> PreviewRows(Dictionary<string, byte[]> entries) =>
        entries.TryGetValue("tree/previews.jsonl", out var bytes)
            ? [.. Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())]
            : [];

    private async Task<byte[]> OfflineExportAsync(SqliteConnection connection, FakeStorage storage, Guid rootId,
        OfflineExportAudience audience, IDocumentPreviewService previews)
    {
        using var context = CreateContext(connection);
        var output = new MemoryStream();
        await new RepositoryExporter(context, storage, previews: previews).ExportAsync(rootId,
            new RepositoryExportFilters(null, null, null, null, ExportVersionSelection.All, null),
            includePermissions: false, output, audience, CancellationToken.None);
        return output.ToArray();
    }

    [Fact]
    public async Task An_offline_export_carries_the_rendered_sidecars_and_the_regular_export_does_not()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection)) await setup.Database.EnsureCreatedAsync();
        var storage = new FakeStorage();
        var seed = await SeedAsync(connection, storage, new DateOnly(2025, 6, 1));
        var pages = new[] { "k/v1.pdf.preview.p0.pdf", "k/v1.pdf.preview.p1.pdf" };
        storage.Objects[pages[0]] = Encoding.UTF8.GetBytes("first preview page");
        storage.Objects[pages[1]] = Encoding.UTF8.GetBytes("second preview page");
        storage.Objects["k/v2.pdf.preview.pdf"] = Encoding.UTF8.GetBytes("v2 preview");
        var previews = new RenditionMap(
            ("k/v1.pdf", pages),
            ("k/v2.pdf", ["k/v2.pdf.preview.pdf"]));

        var entries = await ZipEntriesAsync(await OfflineExportAsync(connection, storage, seed.RepoId, Audience(), previews));

        var rows = PreviewRows(entries);
        Assert.Equal(3, rows.Count);
        Assert.Equal(new HashSet<(Guid, int)> { (seed.V1Id, 0), (seed.V1Id, 1), (seed.V2Id, 0) },
            rows.Select(r => (r.GetProperty("versionId").GetGuid(), r.GetProperty("page").GetInt32())).ToHashSet());
        Assert.All(rows, r => Assert.Equal(".pdf", r.GetProperty("fileExtension").GetString()));
        Assert.All(rows, r => Assert.Equal(JsonValueKind.Null, r.TryGetProperty("contentType", out var ct) ? ct.ValueKind : JsonValueKind.Null));
        Assert.Equal("first preview page", Encoding.UTF8.GetString(entries[$"blobs/{rows.Single(r => r.GetProperty("versionId").GetGuid() == seed.V1Id && r.GetProperty("page").GetInt32() == 0).GetProperty("blobRef").GetString()}"]));
        Assert.Equal("second preview page", Encoding.UTF8.GetString(entries[$"blobs/{rows.Single(r => r.GetProperty("versionId").GetGuid() == seed.V1Id && r.GetProperty("page").GetInt32() == 1).GetProperty("blobRef").GetString()}"]));
        Assert.Equal("v2 preview", Encoding.UTF8.GetString(entries[$"blobs/{rows.Single(r => r.GetProperty("versionId").GetGuid() == seed.V2Id).GetProperty("blobRef").GetString()}"]));
        var manifest = JsonDocument.Parse(entries["manifest.json"]).RootElement;
        Assert.Equal(3, manifest.GetProperty("counts").GetProperty("previews").GetInt32());

        // The regular repository export carries no rendered sidecars at all.
        var regular = await ZipEntriesAsync(await ExportAsync(connection, storage, seed.RepoId, AllVersions));
        Assert.False(regular.ContainsKey("tree/previews.jsonl"));
        Assert.DoesNotContain(regular.Keys, k => k.StartsWith("blobs/", StringComparison.Ordinal) && k.EndsWith(".preview", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_a_tenant_that_refuses_plaintext_doors_each_preview_page_travels_as_an_envelope()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection)) await setup.Database.EnsureCreatedAsync();
        var storage = new FakeStorage();
        var seed = await SeedAsync(connection, storage, new DateOnly(2025, 6, 1));
        storage.Objects["k/v1.pdf.preview.p0.pdf"] = Encoding.UTF8.GetBytes("plain first page");
        storage.Objects["k/v2.pdf.preview.pdf"] = Encoding.UTF8.GetBytes("plain second page");
        var previews = new RenditionMap(
            ("k/v1.pdf", ["k/v1.pdf.preview.p0.pdf"]),
            ("k/v2.pdf", ["k/v2.pdf.preview.pdf"]));
        Task<byte[]> EnvelopeObject(string objectKey, string fileName, CancellationToken _) => Task.FromResult(
            Encoding.UTF8.GetBytes($"ENVELOPE({objectKey}|{fileName})"));

        var entries = await ZipEntriesAsync(await OfflineExportAsync(connection, storage, seed.RepoId,
            Audience(EnvelopeObject), previews));

        var rows = PreviewRows(entries);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("application/pkcs7-mime", r.GetProperty("contentType").GetString()));
        Assert.All(rows, r => Assert.Equal(".pdf", r.GetProperty("fileExtension").GetString()));
        var firstRow = rows.Single(r => r.GetProperty("versionId").GetGuid() == seed.V1Id);
        var first = entries[$"blobs/{firstRow.GetProperty("blobRef").GetString()}"];
        Assert.StartsWith("ENVELOPE(k/v1.pdf.preview.p0.pdf|preview-", Encoding.UTF8.GetString(first), StringComparison.Ordinal);
        Assert.DoesNotContain("plain first page", Encoding.UTF8.GetString(first), StringComparison.Ordinal);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(first)), firstRow.GetProperty("blobRef").GetString());
        Assert.DoesNotContain(entries, e => e.Key.StartsWith("blobs/", StringComparison.Ordinal)
            && Encoding.UTF8.GetString(e.Value).Contains("plain first page", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Key.StartsWith("blobs/", StringComparison.Ordinal)
            && Encoding.UTF8.GetString(e.Value).Contains("plain second page", StringComparison.Ordinal));

        // The archive records the envelope's type for the preview blob, so the client opens it offline as it does online.
        var opened = await OfflineArchive.OpenAsync(new ZipArchiveStorage(await OfflineExportAsync(connection, storage, seed.RepoId, Audience(EnvelopeObject), previews)));
        var preview = Assert.Single(opened.Previews(seed.V1Id));
        Assert.Equal("application/pkcs7-mime", preview.ContentType);
        Assert.Equal("application/pkcs7-mime", opened.ContentTypeOf(preview.Sha256));
    }

    [Fact]
    public async Task A_copy_merged_from_an_export_with_previews_keeps_them_and_evicts_them_with_their_document()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection)) await setup.Database.EnsureCreatedAsync();
        var storage = new FakeStorage();
        var seed = await SeedAsync(connection, storage, new DateOnly(2025, 6, 1));
        storage.Objects["k/v1.pdf.preview.pdf"] = Encoding.UTF8.GetBytes("v1 preview");
        storage.Objects["k/v2.pdf.preview.pdf"] = Encoding.UTF8.GetBytes("v2 preview");
        var previews = new RenditionMap(
            ("k/v1.pdf", ["k/v1.pdf.preview.pdf"]),
            ("k/v2.pdf", ["k/v2.pdf.preview.pdf"]));
        var zip = await OfflineExportAsync(connection, storage, seed.RepoId, Audience(), previews);
        var export = new ZipArchiveStorage(zip);
        var previewRows = PreviewRows(await ZipEntriesAsync(zip));
        var previewShas = previewRows.Select(r => r.GetProperty("blobRef").GetString()!).ToHashSet();

        var directory = Directory.CreateTempSubdirectory("offline-previews-").FullName;
        try
        {
            var copy = await CopyAsync(directory);
            await copy.MergeAsync(export);
            copy.Flush();
            var kept = new DirectoryArchiveStorage(directory);
            var archive = await OfflineArchive.OpenAsync(kept);
            Assert.Single(archive.Previews(seed.V1Id));
            Assert.Single(archive.Previews(seed.V2Id));
            foreach (var sha in previewShas)
            {
                Assert.NotNull(await kept.ReadAsync($"blobs/{sha}"));
            }

            // Evicting (or removing) the document frees its preview pages as well as its content.
            copy.Remove(seed.DocAId);
            copy.Flush();
            copy.Prune();
            foreach (var sha in previewShas)
            {
                Assert.Null(await kept.ReadAsync($"blobs/{sha}"));
            }

            var after = await OfflineArchive.OpenAsync(kept);
            Assert.Empty(after.Previews(seed.V1Id));
            Assert.Empty(after.Previews(seed.V2Id));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
