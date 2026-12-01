using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Alcifra.EndToEndTests;

// Duplicate detection enforced BY DEFAULT at finalize (core #2476; owner 2026-12-01, ADR 1118 — superseding ADR
// 1109's opt-in): the arriving bytes are hashed against the archive and the finalize is refused 409
// DUPLICATE_CONTENT with the candidates as data, unless the caller states the user's explicit "file anyway"
// (allowDuplicate). Machine paths state DuplicatePolicy.Exempt at their own entry point; the rest of this suite
// exercises those entries implicitly — a missed exemption fails the tests that file duplicates there.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-2")]
public class DuplicateContentEnforcementTests
{
    private readonly E2EApiFactory _factory;

    public DuplicateContentEnforcementTests(E2EApiFactory factory) => _factory = factory;

    private static async Task<(Guid DocumentId, string FinalizeHref)> StageAsync(HttpClient client, Guid repo, byte[] bytes)
    {
        var docId = (await TestJson.Post(client, $"/api/documents/{repo}/children", new { name = $"d{Guid.NewGuid():N}"[..9] }))
            .GetProperty("id").GetGuid();
        var version = await TestJson.Post(client, $"/api/documents/{docId}/versions", new { fileExtension = ".txt" });
        using var anon = new HttpClient();
        (await anon.PutAsync(version.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
        return (docId, $"/api/documents/{docId}/versions/{version.GetProperty("id").GetGuid()}");
    }

    private static async Task<Guid> FileAsync(HttpClient client, Guid repo, byte[] bytes)
    {
        var (docId, finalizeHref) = await StageAsync(client, repo, bytes);
        using var finalize = await client.PutAsJsonAsync(finalizeHref, new { });
        Assert.Equal(HttpStatusCode.OK, finalize.StatusCode);
        return docId;
    }

    [Fact]
    public async Task Identical_content_is_refused_by_default_with_the_candidates_and_the_decision_files_it()
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var client = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var repo = (await TestJson.Post(client, "/api/repositories", new { name = $"r{Guid.NewGuid():N}"[..9] })).GetProperty("id").GetGuid();
        var bytes = Encoding.UTF8.GetBytes($"identical-{Guid.NewGuid():N}");

        var first = await FileAsync(client, repo, bytes);

        // The second upload of the SAME bytes, sending NOTHING: the default is now enforce.
        var (_, finalizeHref) = await StageAsync(client, repo, bytes);
        using (var refused = await client.PutAsJsonAsync(finalizeHref, new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("DUPLICATE_CONTENT", problem.GetProperty("errorCode").GetString());
            Assert.Contains(problem.GetProperty("duplicates").EnumerateArray(), d => d.GetProperty("id").GetGuid() == first);
        }

        // The user's explicit decision — allowDuplicate alone, no opt-in marker — files the same pending version.
        using (var allowed = await client.PutAsJsonAsync(finalizeHref, new { allowDuplicate = true }))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    [Fact]
    public async Task The_old_opt_in_marker_is_accepted_and_the_decision_alone_governs()
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var client = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var repo = (await TestJson.Post(client, "/api/repositories", new { name = $"r{Guid.NewGuid():N}"[..9] })).GetProperty("id").GetGuid();
        var bytes = Encoding.UTF8.GetBytes($"identical-{Guid.NewGuid():N}");

        await FileAsync(client, repo, bytes);
        var (_, finalizeHref) = await StageAsync(client, repo, bytes);

        // A client written for the per-request era still compiles and runs: the marker is accepted, and refusal
        // and permission both still turn on the DECISION — nothing on the marker.
        using (var refused = await client.PutAsJsonAsync(finalizeHref, new { requireDuplicateConfirmation = true }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }

        using (var allowed = await client.PutAsJsonAsync(finalizeHref, new { requireDuplicateConfirmation = true, allowDuplicate = true }))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    [Fact]
    public async Task A_check_in_of_identical_content_is_refused_and_the_decision_retries_the_same_check_in()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));

        var repo = (await TestJson.Post(owner, "/api/repositories", new { name = $"r{Guid.NewGuid():N}"[..9] })).GetProperty("id").GetGuid();
        var bytes = Encoding.UTF8.GetBytes($"identical-{Guid.NewGuid():N}");
        var duplicateOf = await FileAsync(owner, repo, bytes);   // an existing document ALREADY holding this content

        var docId = (await TestJson.Post(owner, $"/api/documents/{repo}/children", new { name = "checkin-doc" })).GetProperty("id").GetGuid();
        await UploadConfirmedVersionAsync(owner, docId, "v1");
        var (_, holder) = await SeedAdminAsync(tenantId);
        (await holder.PutAsync($"/api/documents/{docId}/checkout", null)).EnsureSuccessStatusCode();

        // The stash is the DUPLICATE content; the check-in hashes it like any finalize.
        var uploadUrl = (await TestJson.Put(holder, $"/api/documents/{docId}/checkout/working-copy", new { })).GetProperty("uploadUrl").GetString()!;
        using var storage = new HttpClient();
        (await storage.PutAsync(uploadUrl, new ByteArrayContent(bytes))).EnsureSuccessStatusCode();

        using (var refused = await holder.PostAsJsonAsync($"/api/documents/{docId}/checkout/checkin", new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("DUPLICATE_CONTENT", problem.GetProperty("errorCode").GetString());
            Assert.Contains(problem.GetProperty("duplicates").EnumerateArray(), d => d.GetProperty("id").GetGuid() == duplicateOf);
        }

        // The refusal ROLLED BACK — nothing was half-checked-in: the lock is still held, the stash still there.
        Assert.True((await TestJson.Get(holder, $"/api/documents/{docId}")).GetProperty("checkedOut").GetProperty("byMe").GetBoolean());
        Assert.True((await TestJson.Get(holder, "/api/checkouts")).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetGuid() == docId).GetProperty("hasStash").GetBoolean());

        // "File anyway" is the SAME check-in, decided — the endpoint is retryable by design (ADR 1118).
        (await holder.PostAsJsonAsync($"/api/documents/{docId}/checkout/checkin", new { allowDuplicate = true })).EnsureSuccessStatusCode();
        Assert.Empty((await TestJson.Get(holder, "/api/checkouts")).GetProperty("items").EnumerateArray());
    }

    private async Task<(string Email, HttpClient Client)> SeedAdminAsync(Guid tenantId)
    {
        var email = $"dup-{Guid.NewGuid():N}@e2e.local";
        const string password = "dup-1234";
        await _factory.SeedUserAsync(tenantId, email, password, "Editor");
        await _factory.GrantTenantAdminAsync(email); // ACL bypass → CanEditContent on any document
        return (email, _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, password)));
    }

    private static async Task UploadConfirmedVersionAsync(HttpClient client, Guid docId, string content)
    {
        var created = await TestJson.Post(client, $"/api/documents/{docId}/versions", new { fileExtension = ".txt" });
        using var storage = new HttpClient();
        (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes(content)))).EnsureSuccessStatusCode();
        using var finalize = await client.PutAsJsonAsync($"/api/documents/{docId}/versions/{created.GetProperty("id").GetGuid()}", new { });
        Assert.Equal(HttpStatusCode.OK, finalize.StatusCode);
    }
}
