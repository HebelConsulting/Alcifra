using System.Text;
using System.Text.Json;

namespace Alcifra.EndToEndTests;

// The finalize response carries the finished listing row (2026-12-28 analysis: drop the post-upload folder
// relist), so a client can insert it locally and the next listing says exactly the same thing about the row.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class FinalizeRowTests
{
    private readonly E2EApiFactory _factory;

    public FinalizeRowTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Finalize_returns_the_same_row_the_folder_listing_returns()
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var api = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));

        var repoId = (await TestJson.Post(api, "/api/repositories", new { name = $"FR {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var docId = (await TestJson.Post(api, $"/api/documents/{repoId}/children", new { name = $"Finalize row {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();

        var created = await TestJson.Post(api, $"/api/documents/{docId}/versions", new { fileExtension = ".txt" });
        var versionId = created.GetProperty("id").GetGuid();
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes("row body")))).EnsureSuccessStatusCode();
        }

        var finalized = await TestJson.Put(api, $"/api/documents/{docId}/versions/{versionId}", new { allowDuplicate = true });
        var row = finalized.GetProperty("row");
        Assert.Equal(docId, row.GetProperty("id").GetGuid());
        Assert.True(row.GetProperty("hasVersions").GetBoolean());
        Assert.Equal("Basic Entry", row.GetProperty("documentType").GetString());

        var listing = await TestJson.Get(api, $"/api/documents/{repoId}/children");
        var listed = listing.GetProperty("children").EnumerateArray()
            .Single(child => child.GetProperty("id").GetGuid() == docId);

        // The insertion contract: every field of the finalized row matches what a fresh listing says.
        AssertSameJson(row, listed);

        // A NEW VERSION's finalize response carries the refreshed row too (VersionCount 2 here).
        var second = await TestJson.Post(api, $"/api/documents/{docId}/versions", new { fileExtension = ".txt" });
        var secondId = second.GetProperty("id").GetGuid();
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(second.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes("second body")))).EnsureSuccessStatusCode();
        }

        var refinalized = await TestJson.Put(api, $"/api/documents/{docId}/versions/{secondId}", new { allowDuplicate = true });
        var refreshed = refinalized.GetProperty("row");
        Assert.Equal(2, refreshed.GetProperty("versionCount").GetInt32());

        var relisted = (await TestJson.Get(api, $"/api/documents/{repoId}/children")).GetProperty("children").EnumerateArray()
            .Single(child => child.GetProperty("id").GetGuid() == docId);
        AssertSameJson(refreshed, relisted);
    }

    private static void AssertSameJson(JsonElement expected, JsonElement actual)
    {
        Assert.Equal(
            JsonSerializer.Serialize(Sort(expected)),
            JsonSerializer.Serialize(Sort(actual)));

        static object? Sort(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject()
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(p => p.Name, p => Sort(p.Value), StringComparer.Ordinal),
            JsonValueKind.Array => element.EnumerateArray().Select(Sort).ToList(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}
