using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;

namespace Alcifra.EndToEndTests;

// Export reusing the Save archive selection and filters (#3155): CanExport is a tenant-wide gate, so a caller
// holding it may list every active repository through the `scope=export` listings, export several roots in one
// archive (repeated `anchor=`), and import that archive again as separate repositories or under a target folder.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class MultiRootExportTests
{
    private readonly E2EApiFactory _factory;

    public MultiRootExportTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_can_export_caller_lists_and_exports_several_roots_regardless_of_acl_and_imports_them_back()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));

        const string password = "mr-1234";
        var exporterEmail = $"mr-export-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, exporterEmail, password, "Exporter", canExport: true);
        using var exporter = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(exporterEmail, password));

        var noRightEmail = $"mr-none-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, noRightEmail, password, "Nobody");
        using var nobody = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(noRightEmail, password));

        var importerEmail = $"mr-import-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, importerEmail, password, "Importer", canImport: true, isTenantAdmin: true);
        using var importer = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(importerEmail, password));

        var repoA = await SeedRepositoryAsync(owner, "Export A", "Doc A", "a");
        var repoB = await SeedRepositoryAsync(owner, "Export B", "Doc B", "b");

        // The ACL hides both repositories from the exporter's ordinary listing; scope=export is the CanExport
        // listing and shows them, and scope=export is refused to a caller without CanExport.
        var ordinary = await TestJson.Get(exporter, "/api/repositories?limit=200");
        Assert.DoesNotContain(ordinary.GetProperty("repositories").EnumerateArray(), r => r.GetProperty("id").GetGuid() == repoA);
        var scoped = await TestJson.Get(exporter, "/api/repositories?scope=export&limit=200");
        Assert.Contains(scoped.GetProperty("repositories").EnumerateArray(), r => r.GetProperty("id").GetGuid() == repoA);
        Assert.Contains(scoped.GetProperty("repositories").EnumerateArray(), r => r.GetProperty("id").GetGuid() == repoB);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await exporter.GetAsync($"/api/documents/{repoB}/children?scope=export&foldersOnly=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await exporter.GetAsync($"/api/documents/{repoB}/children")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/repositories?scope=export")).StatusCode);

        // Two anchors in one archive, both gated by CanExport; an unknown anchor refuses before any byte.
        var exportResponse = await exporter.GetAsync($"/api/documents/{repoA}/export?versions=all&anchor={repoB}");
        exportResponse.EnsureSuccessStatusCode();
        Assert.Equal("application/zip", exportResponse.Content.Headers.ContentType!.MediaType);
        var zip = await exportResponse.Content.ReadAsByteArrayAsync();
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        using (var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open()))
        {
            var manifest = JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement;
            Assert.Equal(2, manifest.GetProperty("roots").GetArrayLength());
            using var docsReader = new StreamReader(archive.GetEntry("tree/documents.jsonl")!.Open());
            var docsText = await docsReader.ReadToEndAsync();
            Assert.Contains("Doc A", docsText);
            Assert.Contains("Doc B", docsText);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await exporter.GetAsync($"/api/documents/{repoA}/export?anchor={Guid.NewGuid()}")).StatusCode);
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, $"/api/documents/{repoA}/export?anchor={Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, (await exporter.SendAsync(headRequest)).StatusCode);

        // Import as new repositories: one new repository per root.
        using (var content = MultipartOf(zip))
        {
            var imported = await TestJson.Read(await importer.PostAsync("/api/repositories/imports", content));
            Assert.Equal(2, imported.GetProperty("roots").GetArrayLength());
        }

        // Import under a target folder: both roots are grafted beneath it. A fresh source archive, because a
        // re-import of the same archive matches its origin documents and leaves them where they already are.
        var repoC = await SeedRepositoryAsync(owner, "Graft C", "Doc C", "c");
        var repoD = await SeedRepositoryAsync(owner, "Graft D", "Doc D", "d");
        using (var graftExport = await exporter.GetAsync($"/api/documents/{repoC}/export?versions=all&anchor={repoD}"))
        {
            graftExport.EnsureSuccessStatusCode();
            var graftZip = await graftExport.Content.ReadAsByteArrayAsync();
            var targetRepo = (await TestJson.Post(owner, "/api/repositories", new { name = $"Graft target {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            var target = (await TestJson.Post(owner, $"/api/documents/{targetRepo}/children", new { name = "Target" })).GetProperty("id").GetGuid();
            using var content = MultipartOf(graftZip);
            var grafted = await TestJson.Read(await importer.PostAsync($"/api/documents/{target}/imports?merge=false", content));
            var roots = grafted.GetProperty("roots").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();
            Assert.Equal(2, roots.Count);
            var children = await TestJson.Get(importer, $"/api/documents/{target}/children?limit=200");
            var childIds = children.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).ToHashSet();
            Assert.All(roots, id => Assert.Contains(id, childIds));
        }

        // The CLI's export command: all shared repositories in one archive through the same scope=export listing.
        var cliApi = new AlcifraApi(exporter);
        var hypermedia = new Hypermedia(cliApi);
        var outPath = Path.GetTempFileName();
        try
        {
            var (bytes, roots) = await DocumentExportCommand.ExportToFileAsync(
                cliApi, hypermedia, null, [], null, activeOnly: false, includePermissions: false,
                allRepositories: true, outPath, CancellationToken.None);
            Assert.True(bytes > 0);
            Assert.True(roots >= 2);
            using var cliArchive = ZipFile.OpenRead(outPath);
            using var reader = new StreamReader(cliArchive.GetEntry("manifest.json")!.Open());
            var manifest = JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement;
            Assert.True(manifest.GetProperty("roots").GetArrayLength() >= 2);
        }
        finally
        {
            File.Delete(outPath);
        }
    }

    private static async Task<Guid> SeedRepositoryAsync(HttpClient owner, string repoName, string docName, string payload)
    {
        var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"{repoName} {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var docId = (await TestJson.Post(owner, $"/api/documents/{repoId}/children", new { name = docName })).GetProperty("id").GetGuid();
        var created = await TestJson.Post(owner, $"/api/documents/{docId}/versions", new { fileExtension = ".txt" });
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes($"{payload}-{Guid.NewGuid():N}")))).EnsureSuccessStatusCode();
        }
        await TestJson.Put(owner, $"/api/documents/{docId}/versions/{created.GetProperty("id").GetGuid()}", new { allowDuplicate = true });
        return repoId;
    }

    private static MultipartFormDataContent MultipartOf(byte[] zip)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "import.zip");
        return content;
    }
}
