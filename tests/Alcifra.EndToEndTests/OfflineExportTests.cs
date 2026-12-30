using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// The offline export (ADR 0927; #1759): what the caller may read, as the regular exporter writes it, for the phone's
// offline copy. The owner's "ultimate test" starts here: for a caller who may read everything it IS the regular
// export, plus the folder chain above its anchor; for anyone else it is that export cut to what they may read.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class OfflineExportTests
{
    private readonly E2EApiFactory _factory;

    public OfflineExportTests(E2EApiFactory factory) => _factory = factory;

    private sealed record Setup(Guid TenantId, HttpClient Owner, HttpClient Admin, Guid RepoId, Guid FolderId, Guid ReportId, Guid NotesId);

    private async Task<Setup> SetUpAsync()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var email = $"admin-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, email, "export-1234", "Admin");
        await _factory.GrantTenantAdminAsync(email);
        var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "export-1234"));

        var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"Offline {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var folderId = (await TestJson.Post(owner, $"/api/documents/{repoId}/children", new { name = "Contracts" })).GetProperty("id").GetGuid();
        var reportId = await DocumentWithContentAsync(owner, folderId, "Report");
        var notesId = await DocumentWithContentAsync(owner, folderId, "Notes");
        return new Setup(tenantId, owner, admin, repoId, folderId, reportId, notesId);
    }

    private static async Task<Guid> DocumentWithContentAsync(HttpClient client, Guid parentId, string name)
    {
        var id = (await TestJson.Post(client, $"/api/documents/{parentId}/children", new { name })).GetProperty("id").GetGuid();
        // A PDF original: the export carries the document's own annotation rows, which apply only where native (ADR 1268).
        var created = await TestJson.Post(client, $"/api/documents/{id}/versions", new { fileExtension = ".pdf" });
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes($"{name}-{Guid.NewGuid():N}")))).EnsureSuccessStatusCode();
        }

        await TestJson.Put(client, $"/api/documents/{id}/versions/{created.GetProperty("id").GetGuid()}", new { allowDuplicate = true });
        return id;
    }

    private static async Task<ZipArchive> ZipAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
    }

    private static async Task<string> OfflineHrefAsync(HttpClient client, Guid documentId) =>
        (await TestJson.Get(client, $"/api/documents/{documentId}")).GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == "offlineExport").GetProperty("href").GetString()!;

    private static List<JsonElement> Lines(ZipArchive archive, string path)
    {
        using var reader = new StreamReader(archive.GetEntry(path)!.Open());
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())];
    }

    private static JsonElement Manifest(ZipArchive archive)
    {
        using var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open());
        return JsonDocument.Parse(reader.ReadToEnd()).RootElement.Clone();
    }

    private static HashSet<Guid> Ids(ZipArchive archive, string path, string property = "id") =>
        [.. Lines(archive, path).Select(l => l.GetProperty(property).GetGuid())];

    [Fact]
    public async Task The_offline_export_carries_annotation_base_fields_and_document_tags()
    {
        var s = await SetUpAsync();
        await TestJson.Put(s.Owner, $"/api/documents/{s.ReportId}/tags", new { tags = new[] { "Urgent", "Q3-2026" } });
        var versions = await TestJson.Get(s.Owner, $"/api/documents/{s.ReportId}/versions");
        var versionId = versions.GetProperty("versions").EnumerateArray().First().GetProperty("id").GetGuid();
        var note = await TestJson.Post(s.Owner, $"/api/documents/{s.ReportId}/versions/{versionId}/annotations", new
        {
            pageIndex = 0,
            positionX = 0.25,
            positionY = 0.4,
            text = "Offline base note",
            color = "#FFEB3B",
            textStyle = new { fontFamily = "Arial", fontSizePx = 36, sizeBasis = 0, bold = true, italic = false, underline = false, strikethrough = false },
        });
        var noteId = note.GetProperty("id").GetGuid();

        using var offline = await ZipAsync(s.Admin, await OfflineHrefAsync(s.Admin, s.FolderId));
        var tags = Lines(offline, "tree/document-tags.jsonl");
        Assert.Contains(tags, t => t.GetProperty("documentId").GetGuid() == s.ReportId && t.GetProperty("tag").GetString() == "urgent");
        Assert.Contains(tags, t => t.GetProperty("documentId").GetGuid() == s.ReportId && t.GetProperty("tag").GetString() == "q3-2026");

        var row = Assert.Single(Lines(offline, "tree/annotations.jsonl"), a => a.GetProperty("id").GetGuid() == noteId);
        var style = row.GetProperty("textStyle");
        Assert.Equal("Arial", style.GetProperty("fontFamily").GetString());
        Assert.Equal(36, style.GetProperty("fontSizePx").GetInt32());
        Assert.True(style.GetProperty("bold").GetBoolean());
        Assert.Equal(JsonValueKind.String, row.GetProperty("updatedAt").ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("etag").GetString()));

        // Offline write-back (#532): the caller is recorded so the copy recognises their own chat messages, and
        // each folder carries what the server would let it create, with the mask versions the New form reads.
        var who = await TestJson.Get(s.Admin, "/api/diagnostics/whoami");
        using (var sourceReader = new StreamReader(offline.GetEntry("sync/source.json")!.Open()))
        {
            var source = JsonDocument.Parse(sourceReader.ReadToEnd()).RootElement;
            Assert.Equal(who.GetProperty("userId").GetGuid(), source.GetProperty("userId").GetGuid());
        }

        var folderKinds = Assert.Single(Lines(offline, "sync/create-kinds.jsonl"), k => k.GetProperty("documentId").GetGuid() == s.FolderId);
        Assert.Contains(folderKinds.GetProperty("kinds").EnumerateArray(), k =>
            k.GetProperty("name").GetString() == "Folder" && k.GetProperty("maskVersionId").ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task For_a_caller_who_may_read_everything_it_is_the_regular_export_plus_the_folder_chain()
    {
        var s = await SetUpAsync();

        using var regular = await ZipAsync(s.Admin, $"/api/documents/{s.FolderId}/export?versions=active");
        using var offline = await ZipAsync(s.Admin, await OfflineHrefAsync(s.Admin, s.FolderId));

        Assert.True(Manifest(offline).GetProperty("offline").GetBoolean());
        Assert.Equal("current", Manifest(offline).GetProperty("filters").GetProperty("versions").GetString());
        Assert.Equal(Ids(regular, "tree/documents.jsonl").Append(s.RepoId).ToHashSet(), Ids(offline, "tree/documents.jsonl"));
        Assert.Equal(Ids(regular, "tree/versions.jsonl"), Ids(offline, "tree/versions.jsonl"));
        Assert.Equal(
            regular.Entries.Where(e => e.FullName.StartsWith("blobs/", StringComparison.Ordinal)).Select(e => e.FullName).Order(),
            offline.Entries.Where(e => e.FullName.StartsWith("blobs/", StringComparison.Ordinal)).Select(e => e.FullName).Order());
    }

    [Fact]
    public async Task A_viewer_gets_only_what_they_may_read_and_a_single_document_comes_with_its_folders()
    {
        var s = await SetUpAsync();
        await TestJson.Put(s.Owner, $"/api/documents/{s.NotesId}/acl-entries/inheritance", new { breaksInheritance = true });
        var viewerEmail = $"viewer-{Guid.NewGuid():N}@e2e.local";
        var viewerId = await _factory.SeedUserAsync(s.TenantId, viewerEmail, "ViewerPw123!", "Viewer");
        await TestJson.Put(s.Owner, $"/api/documents/{s.RepoId}/acl-entries/users/{viewerId}", new { canSee = true, canReadContent = true });
        using var viewer = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(viewerEmail, "ViewerPw123!"));

        using var folder = await ZipAsync(viewer, await OfflineHrefAsync(viewer, s.RepoId));
        var documents = Ids(folder, "tree/documents.jsonl");
        Assert.Contains(s.ReportId, documents);
        Assert.DoesNotContain(s.NotesId, documents);   // never named to a caller who cannot see it

        // One document alone, as the phone keeps an opened one: with the folders above it, metadata only.
        using var single = await ZipAsync(viewer, await OfflineHrefAsync(viewer, s.ReportId));
        Assert.Equal(new HashSet<Guid> { s.RepoId, s.FolderId, s.ReportId }, Ids(single, "tree/documents.jsonl"));
        Assert.Equal([s.ReportId], Lines(single, "tree/versions.jsonl").Select(v => v.GetProperty("documentId").GetGuid()));
        var parents = Lines(single, "tree/documents.jsonl").ToDictionary(d => d.GetProperty("id").GetGuid(), d => d.GetProperty("parentId"));
        Assert.Equal(s.FolderId, parents[s.ReportId].GetGuid());
        Assert.Equal(s.RepoId, parents[s.FolderId].GetGuid());
    }

    [Fact]
    public async Task Each_offline_export_is_recorded_and_a_tenant_that_forbids_the_copy_refuses_it()
    {
        var s = await SetUpAsync();
        var href = await OfflineHrefAsync(s.Admin, s.ReportId);
        Assert.Equal(HttpStatusCode.OK, (await s.Admin.SendAsync(new HttpRequestMessage(HttpMethod.Head, href))).StatusCode);
        using (await ZipAsync(s.Admin, href))
        {
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            Assert.True(await db.AuditEvents.IgnoreQueryFilters().AnyAsync(e => e.TenantId == s.TenantId && e.Action == "Document.OfflineExported" && e.TargetId == s.ReportId));
            var tenant = await db.Tenants.SingleAsync(t => t.Id == s.TenantId);
            tenant.OfflineCacheAllowed = false;
            await db.SaveChangesAsync();
        }

        var refused = await s.Admin.GetAsync(href);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("OFFLINE_EXPORT_NOT_ALLOWED", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // ADR 0959 (#1881): the offline export follows a reference to a document in another repository and brings it in;
    // a reference to one the caller may not see is not listed, as online; the repository export does not follow.
    [Fact]
    public async Task The_offline_export_follows_references_out_of_its_scope_and_the_repository_export_does_not()
    {
        var s = await SetUpAsync();
        var otherRepo = (await TestJson.Post(s.Owner, "/api/repositories", new { name = $"Elsewhere {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var referenced = await DocumentWithContentAsync(s.Owner, otherRepo, "Framework agreement");
        var hidden = await DocumentWithContentAsync(s.Owner, otherRepo, "Board minutes");
        await TestJson.Put(s.Owner, $"/api/documents/{hidden}/acl-entries/inheritance", new { breaksInheritance = true });
        await TestJson.Post(s.Owner, $"/api/documents/{s.FolderId}/references", new { targetId = referenced });
        await TestJson.Post(s.Owner, $"/api/documents/{s.FolderId}/references", new { targetId = hidden });

        var viewerEmail = $"viewer-{Guid.NewGuid():N}@e2e.local";
        var viewerId = await _factory.SeedUserAsync(s.TenantId, viewerEmail, "ViewerPw123!", "Viewer");
        foreach (var repo in new[] { s.RepoId, otherRepo })
        {
            await TestJson.Put(s.Owner, $"/api/documents/{repo}/acl-entries/users/{viewerId}", new { canSee = true, canReadContent = true });
        }

        using var viewer = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(viewerEmail, "ViewerPw123!"));
        using var offline = await ZipAsync(viewer, await OfflineHrefAsync(viewer, s.FolderId));
        var documents = Ids(offline, "tree/documents.jsonl");
        Assert.Contains(referenced, documents);
        Assert.Contains(otherRepo, documents);   // the folder chain above the target, metadata only
        Assert.DoesNotContain(hidden, documents);
        Assert.Contains(referenced, Lines(offline, "tree/versions.jsonl").Select(v => v.GetProperty("documentId").GetGuid()));
        Assert.Equal([referenced], Ids(offline, "tree/referenced.jsonl", "documentId"));
        var rows = Lines(offline, "tree/references.jsonl").ToDictionary(r => r.GetProperty("targetDocumentId").GetGuid());
        Assert.Equal("Framework agreement", rows[referenced].GetProperty("targetName").GetString());
        Assert.False(rows.ContainsKey(hidden));   // as online: not listed (ADR 0765)

        using var regular = await ZipAsync(s.Admin, $"/api/documents/{s.FolderId}/export");
        Assert.DoesNotContain(referenced, Ids(regular, "tree/documents.jsonl"));
        Assert.Null(regular.GetEntry("tree/referenced.jsonl"));
        Assert.Empty(Lines(regular, "tree/references.jsonl"));
    }
}
