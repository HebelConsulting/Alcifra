using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Alcifra.EndToEndTests;

// The two additive performance seams of the browser path: the combined upload start (duplicate probe + child +
// Pending version + presigned PUT in one request) and the detail panel embedded in the document resource.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-2")]
public class CombinedUploadAndDetailApiTests(E2EApiFactory factory)
{
    [Fact]
    public async Task Upload_start_creates_document_and_pending_version_and_carries_duplicates_as_data()
    {
        var (clientId, secret, _) = await factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var api = factory.CreateAuthedClient(await factory.GetTokenAsync(clientId, secret));
        var repoId = (await TestJson.Post(api, "/api/repositories", new { name = $"Up {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();

        const string content = "combined upload content\n";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

        var started = await TestJson.Post(api, $"/api/documents/{repoId}/uploads",
            new { name = "first", fileExtension = ".txt", sha256Hash = hash });
        var documentId = started.GetProperty("documentId").GetGuid();
        var versionId = started.GetProperty("versionId").GetGuid();
        var uploadUrl = started.GetProperty("uploadUrl").GetString()!;
        var finalizeHref = started.GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == "self").GetProperty("href").GetString();
        Assert.Equal($"/api/documents/{documentId}/versions/{versionId}", finalizeHref);

        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(uploadUrl, new ByteArrayContent(Encoding.UTF8.GetBytes(content)))).EnsureSuccessStatusCode();
        }

        var finalized = await TestJson.Put(api, finalizeHref!, new { allowDuplicate = false });
        Assert.Equal("first", finalized.GetProperty("row").GetProperty("name").GetString());

        // A second start with the same content meets the duplicate check as 409 data naming the candidate
        // (with its path), and writes nothing.
        using var duplicateResponse = await api.PostAsJsonAsync($"/api/documents/{repoId}/uploads",
            new { name = "second", fileExtension = ".txt", sha256Hash = hash });
        Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);
        var problem = JsonDocument.Parse(await duplicateResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("DUPLICATE_CONTENT", problem.GetProperty("errorCode").GetString());
        var candidate = problem.GetProperty("duplicates").EnumerateArray()
            .Single(d => d.GetProperty("id").GetGuid() == documentId);
        Assert.False(string.IsNullOrEmpty(candidate.GetProperty("path").GetString()));
        Assert.Single((await TestJson.Get(api, $"/api/documents/{repoId}/children")).GetProperty("children").EnumerateArray());

        // AllowDuplicate answers the dialog and starts the upload; finalize accepts the same decision.
        var second = await TestJson.Post(api, $"/api/documents/{repoId}/uploads",
            new { name = "second", fileExtension = ".txt", sha256Hash = hash, allowDuplicate = true });
        var secondDoc = second.GetProperty("documentId").GetGuid();
        var secondVersion = second.GetProperty("versionId").GetGuid();
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(second.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes(content)))).EnsureSuccessStatusCode();
        }

        await TestJson.Put(api, $"/api/documents/{secondDoc}/versions/{secondVersion}", new { allowDuplicate = true });

        // A taken name is the other 409 code, and also writes nothing.
        using var conflictResponse = await api.PostAsJsonAsync($"/api/documents/{repoId}/uploads",
            new { name = "first", fileExtension = ".txt", sha256Hash = new string('0', 64) });
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
        var conflict = JsonDocument.Parse(await conflictResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("DOCUMENT_NAME_CONFLICT", conflict.GetProperty("errorCode").GetString());
        Assert.Equal(2, (await TestJson.Get(api, $"/api/documents/{repoId}/children")).GetProperty("children").GetArrayLength());
    }

    [Fact]
    public async Task Include_panel_embeds_mask_index_data_tags_subscription_and_versions()
    {
        var (clientId, secret, _) = await factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var api = factory.CreateAuthedClient(await factory.GetTokenAsync(clientId, secret));
        var repoId = (await TestJson.Post(api, "/api/repositories", new { name = $"Panel {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();

        const string content = "panel content\n";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var started = await TestJson.Post(api, $"/api/documents/{repoId}/uploads",
            new { name = "panel-doc", fileExtension = ".txt", sha256Hash = hash });
        var documentId = started.GetProperty("documentId").GetGuid();
        var versionId = started.GetProperty("versionId").GetGuid();
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(started.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes(content)))).EnsureSuccessStatusCode();
        }

        await TestJson.Put(api, $"/api/documents/{documentId}/versions/{versionId}", new { allowDuplicate = false });

        using var before = await api.GetAsync($"/api/documents/{documentId}");
        var etag = before.Headers.ETag!.Tag;
        using var tagRequest = new HttpRequestMessage(HttpMethod.Put, $"/api/documents/{documentId}/tags")
        {
            Content = JsonContent.Create(new { tags = new[] { "panel-tag" } }),
        };
        tagRequest.Headers.TryAddWithoutValidation("If-Match", etag);
        (await api.SendAsync(tagRequest)).EnsureSuccessStatusCode();

        var plain = await TestJson.Get(api, $"/api/documents/{documentId}");
        Assert.False(plain.TryGetProperty("panel", out _));

        var paneled = await TestJson.Get(api, $"/api/documents/{documentId}?include=panel");
        var panel = paneled.GetProperty("panel");
        Assert.True(panel.GetProperty("mask").TryGetProperty("name", out _));
        Assert.True(panel.GetProperty("indexData").TryGetProperty("fields", out _));
        Assert.Contains(panel.GetProperty("tags").EnumerateArray(), t => t.GetString() == "panel-tag");
        Assert.False(panel.GetProperty("subscribed").GetBoolean());
        Assert.Contains(panel.GetProperty("versions").GetProperty("versions").EnumerateArray(), v => v.GetProperty("id").GetGuid() == versionId);
    }
}
