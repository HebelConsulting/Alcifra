using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.Domain.Masks;

namespace Alcifra.EndToEndTests;

// Listing a folder in pages (#2907): sorted/filtered server-side so a parent with hundreds of children returns one
// page of 200 at a time, plus the folders-only projections the tree uses so it never fetches and discards documents.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class ChildrenPagingTests
{
    private readonly E2EApiFactory _factory;

    public ChildrenPagingTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Sorted_and_filtered_listings_page_with_offset_cursors_in_display_order()
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"Paging {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var folderId = (await TestJson.Post(owner, $"/api/documents/{repoId}/children", new { name = "paged" })).GetProperty("id").GetGuid();

        var alpha = await CreateAsync(owner, folderId, "alpha", tags: ["urgent"]);
        var beta = await CreateAsync(owner, folderId, "beta", tags: ["later"]);
        var gamma = await CreateAsync(owner, folderId, "gamma", tags: ["urgent", "reviewed"]);
        var delta = await CreateAsync(owner, folderId, "delta");
        var subfolder = (await TestJson.Post(owner, $"/api/documents/{folderId}/children",
            new { name = "Zeta folder", maskId = WellKnownMaskIds.Folder })).GetProperty("id").GetGuid();
        _ = delta;

        // Name sort: folders first (alphabetical), then documents alphabetically; limit 2 gives an offset cursor.
        var first = await GetJson(owner, $"/api/documents/{folderId}/children?sort=name&limit=2");
        Assert.Equal(["Zeta folder", "alpha"], Names(first));
        var next = NextHref(first);
        Assert.NotNull(next);

        var second = await GetJson(owner, next!);
        Assert.Equal(["beta", "delta"], Names(second));
        var third = await GetJson(owner, NextHref(second)!);
        Assert.Equal(["gamma"], Names(third));
        Assert.Null(NextHref(third));

        // Descending documents, folders still on top.
        var descending = await GetJson(owner, $"/api/documents/{folderId}/children?sort=name&order=desc&limit=2");
        Assert.Equal(["Zeta folder", "gamma"], Names(descending));

        // Tags order: folders first, then documents by their first tag (none, later, reviewed, urgent).
        var byTags = await GetJson(owner, $"/api/documents/{folderId}/children?sort=tags&limit=10");
        Assert.Equal(["Zeta folder", "delta", "beta", "gamma", "alpha"], Names(byTags));

        // Server-side filters apply before paging: name, tags, and the computed type/owner columns.
        Assert.Equal(["beta"], Names(await GetJson(owner, $"/api/documents/{folderId}/children?sort=name&name=bet")));
        Assert.Equal(["alpha", "gamma"], Names(await GetJson(owner, $"/api/documents/{folderId}/children?sort=name&tags=urgent")));

        var all = await GetJson(owner, $"/api/documents/{folderId}/children?sort=name&limit=10");
        var sampleRow = all.GetProperty("children").EnumerateArray().First(c => c.GetProperty("name").GetString() == "alpha");
        var typePrefix = sampleRow.GetProperty("documentType").GetString()![..3];
        var typed = await GetJson(owner, $"/api/documents/{folderId}/children?sort=name&type={Uri.EscapeDataString(typePrefix)}");
        Assert.DoesNotContain("Zeta folder", Names(typed));

        // A service account's rows carry no USER display name (the owner column is the filing user, if any): the
        // owner filter still runs server-side and matches none — proving the computed-column filter translates.
        var owned = await GetJson(owner, $"/api/documents/{folderId}/children?sort=name&owner=svc-");
        Assert.Empty(Names(owned));
    }

    [Fact]
    public async Task Folders_only_projections_drop_documents_from_children_and_references()
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"Tree {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var folderId = (await TestJson.Post(owner, $"/api/documents/{repoId}/children", new { name = "shelf" })).GetProperty("id").GetGuid();
        var docId = await CreateAsync(owner, folderId, "loose-document");
        var subfolderId = (await TestJson.Post(owner, $"/api/documents/{folderId}/children",
            new { name = "real-folder", maskId = WellKnownMaskIds.Folder })).GetProperty("id").GetGuid();
        await TestJson.Post(owner, $"/api/documents/{folderId}/references", new { targetId = docId });
        await TestJson.Post(owner, $"/api/documents/{folderId}/references", new { targetId = subfolderId });

        var children = await GetJson(owner, $"/api/documents/{folderId}/children?foldersOnly=true");
        Assert.Equal(["real-folder"], Names(children));

        var references = await GetJson(owner, $"/api/documents/{folderId}/references?foldersOnly=true");
        Assert.Equal(["real-folder"], references.GetProperty("references").EnumerateArray()
            .Select(r => r.GetProperty("name").GetString()).ToList());
    }

    private static async Task<Guid> CreateAsync(HttpClient owner, Guid parentId, string name, string[]? tags = null)
    {
        var id = (await TestJson.Post(owner, $"/api/documents/{parentId}/children", new { name })).GetProperty("id").GetGuid();
        await TestJson.Put(owner, $"/api/documents/{id}/mask", new { maskId = WellKnownMaskIds.BasicEntry });
        if (tags is { Length: > 0 })
        {
            await TestJson.Put(owner, $"/api/documents/{id}/tags", new { tags });
        }

        return id;
    }

    private static async Task<JsonElement> GetJson(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static List<string?> Names(JsonElement page) =>
        [.. page.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("name").GetString())];

    private static string? NextHref(JsonElement page) =>
        page.GetProperty("links").EnumerateArray()
            .Where(l => l.GetProperty("rel").GetString() == "next")
            .Select(l => l.GetProperty("href").GetString())
            .FirstOrDefault();
}
