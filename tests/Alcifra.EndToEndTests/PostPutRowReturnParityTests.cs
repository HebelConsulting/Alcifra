using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcifra.Domain.Masks;
using UglyToad.PdfPig.Writer;

namespace Alcifra.EndToEndTests;

// The row a POST/PUT answers with is the listing's own row (ADR 1280, issue #3085): a client that inserts the
// returned row without re-listing must show exactly what the next listing shows. These tests compare the
// returned row with the row the listing returns after the write, for the main row families.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class PostPutRowReturnParityTests
{
    private readonly E2EApiFactory _factory;

    public PostPutRowReturnParityTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Repository_and_child_create_rename_and_move_return_the_listed_rows()
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));

        var repository = await TestJson.Post(owner, "/api/repositories", new { name = $"Parity {Guid.NewGuid():N}" });
        var repositoryId = repository.GetProperty("id").GetGuid();
        var listedRepository = (await TestJson.Get(owner, "/api/repositories")).GetProperty("repositories").EnumerateArray()
            .Single(r => r.GetProperty("id").GetGuid() == repositoryId);
        AssertSameRow(listedRepository, repository);

        var folder = await TestJson.Post(owner, $"/api/documents/{repositoryId}/children",
            new { name = "First", maskId = WellKnownMaskIds.Folder });
        var folderId = folder.GetProperty("id").GetGuid();
        AssertSameRow(await ListedChildAsync(owner, repositoryId, folderId), folder);

        var renamed = await PutWithIfMatchAsync(owner, $"/api/documents/{folderId}",
            await ETagAsync(owner, $"/api/documents/{folderId}"), new { name = "Renamed" });
        Assert.Equal("Renamed", renamed.GetProperty("name").GetString());
        AssertSameRow(await ListedChildAsync(owner, repositoryId, folderId), renamed);

        var destination = await TestJson.Post(owner, $"/api/documents/{repositoryId}/children",
            new { name = "Destination", maskId = WellKnownMaskIds.Folder });
        var destinationId = destination.GetProperty("id").GetGuid();
        var moved = await PutWithIfMatchAsync(owner, $"/api/documents/{folderId}/parent",
            await ETagAsync(owner, $"/api/documents/{folderId}"), new { parentId = destinationId });
        Assert.Equal(folderId, moved.GetProperty("id").GetGuid());
        AssertSameRow(await ListedChildAsync(owner, destinationId, folderId), moved);
    }

    [Fact]
    public async Task User_create_and_rename_return_the_listed_rows()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        var actorEmail = $"user-rows-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, actorEmail, "actor-1234", "User Rows Admin", canManageUsers: true);
        await _factory.GrantCanImpersonateAsync(actorEmail);
        using var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(actorEmail, "actor-1234"));

        var email = $"created-{Guid.NewGuid():N}@e2e.local";
        var created = await TestJson.Post(admin, "/api/users", new { email, displayName = "Created User" });
        var userId = created.GetProperty("id").GetGuid();

        async Task<JsonElement> ListedAsync() =>
            (await TestJson.Get(admin, "/api/users")).GetProperty("users").EnumerateArray()
                .Single(u => u.GetProperty("id").GetGuid() == userId);

        AssertSameRow(await ListedAsync(), created);

        var renamed = await TestJson.Put(admin, $"/api/users/{userId}", new { displayName = "Renamed User" });
        AssertSameRow(await ListedAsync(), renamed);
    }

    [Fact]
    public async Task Mask_and_tag_saves_carry_the_listing_row_beside_their_resource()
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var repositoryId = (await TestJson.Post(owner, "/api/repositories", new { name = $"Rows {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var folderId = (await TestJson.Post(owner, $"/api/documents/{repositoryId}/children",
            new { name = "Folder", maskId = WellKnownMaskIds.Folder })).GetProperty("id").GetGuid();
        var documentId = (await TestJson.Post(owner, $"/api/documents/{folderId}/children", new { name = "Tagged" })).GetProperty("id").GetGuid();

        var mask = await TestJson.Put(owner, $"/api/documents/{documentId}/mask", new { maskId = WellKnownMaskIds.BasicEntry });
        AssertSameRow(await ListedChildAsync(owner, folderId, documentId), mask.GetProperty("row"));

        var tags = await TestJson.Put(owner, $"/api/documents/{documentId}/tags", new { tags = new[] { "alpha", "beta" } });
        AssertSameRow(await ListedChildAsync(owner, folderId, documentId), tags.GetProperty("row"));
    }

    [Fact]
    public async Task Typed_contact_and_appointment_creates_return_the_collection_rows()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        var email = $"parity-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, email, "parity-1234", "Parity User");
        using var user = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "parity-1234"));
        var personalId = (await TestJson.Post(user, "/api/me/personal-repository", new { })).GetProperty("id").GetGuid();
        var spaces = (await TestJson.Get(user, $"/api/documents/{personalId}/children")).GetProperty("children").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("id").GetGuid());

        var contact = await TestJson.Post(user, $"/api/documents/{spaces["My Addressbook"]}/contacts",
            new
            {
                formattedName = "Anna Meyer",
                givenName = "Anna",
                familyName = "Meyer",
                organization = "Contoso",
                emails = new[] { new { value = "anna@example.test", type = "work" } },
            });
        var contactId = contact.GetProperty("id").GetGuid();
        var listedContact = (await TestJson.Get(user, $"/api/documents/{spaces["My Addressbook"]}/contacts"))
            .GetProperty("contacts").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == contactId);
        AssertSameRow(listedContact, contact);

        var appointment = await TestJson.Post(user, $"/api/documents/{spaces["My Calendar"]}/appointments",
            new { summary = "Parity sync", start = "2027-03-11T09:00:00Z", end = "2027-03-11T10:00:00Z", location = "Room 1" });
        var appointmentId = appointment.GetProperty("id").GetGuid();
        var listedAppointment = (await TestJson.Get(user, $"/api/documents/{spaces["My Calendar"]}/appointments"))
            .GetProperty("appointments").EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == appointmentId);
        AssertSameRow(listedAppointment, appointment);
    }


    [Fact]
    public async Task Intray_object_operations_return_the_listed_rows()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        var email = $"intray-rows-{Guid.NewGuid():N}@e2e.local";
        var userId = await _factory.SeedUserAsync(tenantId, email, "u-1234", "IntrayRowsUser", canManageRepositories: true);
        var groupId = await _factory.SeedGroupWithMemberAsync(tenantId, $"Rows Team {Guid.NewGuid():N}", userId);
        using var api = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "u-1234"));

        async Task<string> StageAsync(byte[] bytes, string extension = ".txt")
        {
            var name = $"rows-{Guid.NewGuid():N}{extension}";
            var upload = await TestJson.Post(api, "/api/intray", new { fileName = name });
            using var storage = new HttpClient();
            (await storage.PutAsync(upload.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
            return name;
        }

        async Task<JsonElement> ListedAsync(string name, string query)
        {
            var items = (await TestJson.Get(api, $"/api/intray{query}")).GetProperty("items").EnumerateArray().ToList();
            return items.Single(i => i.GetProperty("name").GetString() == name);
        }

        // SetMask: the returned item row is the listing's row, before and after clearing the staged mask.
        var masked = await StageAsync(Encoding.UTF8.GetBytes("mask me"));
        var withMask = await TestJson.Put(api, $"/api/intray/{masked}/mask", new { name = "Staged" });
        AssertSameIntrayRow(await ListedAsync(masked, ""), withMask);
        Assert.True(withMask.GetProperty("hasMask").GetBoolean());
        var cleared = await TestJson.Put(api, $"/api/intray/{masked}/mask", new { });
        AssertSameIntrayRow(await ListedAsync(masked, ""), cleared);
        Assert.False(cleared.GetProperty("hasMask").GetBoolean());

        // Move: the answer is the destination row (group intray, then back into the caller's own).
        var moved = await StageAsync(Encoding.UTF8.GetBytes("move me"));
        var inGroup = await TestJson.Put(api, $"/api/intray/{moved}/parent", new { targetGroupId = groupId });
        AssertSameIntrayRow(await ListedAsync(moved, "?includeGroups=true"), inGroup);
        Assert.Equal(groupId, inGroup.GetProperty("groupId").GetGuid());
        var backHome = await TestJson.Put(api, $"/api/intray/{moved}/parent?group={groupId}", new { targetUserId = userId });
        AssertSameIntrayRow(await ListedAsync(moved, ""), backHome);
        Assert.Equal(JsonValueKind.Null, backHome.GetProperty("groupId").ValueKind);

        // Page operations answer names plus the listing rows of exactly those names.
        var pdf = await StageAsync(Pdf(300, 400), ".pdf");
        var split = await TestJson.Post(api, $"/api/intray/{pdf}/pages/split", new { });
        var splitNames = split.GetProperty("names").EnumerateArray().Select(n => n.GetString()!).ToList();
        var splitRows = split.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, splitNames.Count);
        Assert.Equal(splitNames.Count, splitRows.Count);
        for (var i = 0; i < splitNames.Count; i++)
        {
            AssertSameIntrayRow(await ListedAsync(splitNames[i], ""), splitRows[i]);
        }

        var joinedName = $"joined-{Guid.NewGuid():N}.pdf";
        var joined = await TestJson.Post(api, "/api/intray/from-items", new { names = new[] { splitNames[1], splitNames[0] }, name = joinedName });
        Assert.Equal(joinedName, joined.GetProperty("names").EnumerateArray().Single().GetString());
        AssertSameIntrayRow(await ListedAsync(joinedName, ""), joined.GetProperty("rows").EnumerateArray().Single());

        var deskewed = await TestJson.Post(api, $"/api/intray/{pdf}/deskew", new { });
        AssertSameIntrayRow(await ListedAsync(deskewed.GetProperty("names").EnumerateArray().Single().GetString()!, ""),
            deskewed.GetProperty("rows").EnumerateArray().Single());

        var cut = await TestJson.Post(api, $"/api/intray/{pdf}/patch-codes", new { });
        AssertSameIntrayRow(await ListedAsync(cut.GetProperty("names").EnumerateArray().Single().GetString()!, ""),
            cut.GetProperty("rows").EnumerateArray().Single());

        var processed = await TestJson.Post(api, $"/api/intray/{pdf}/processed", new { });
        var processedNames = processed.GetProperty("names").EnumerateArray().Select(n => n.GetString()!).ToList();
        var processedRows = processed.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(processedNames.Count, processedRows.Count);
        for (var i = 0; i < processedNames.Count; i++)
        {
            AssertSameIntrayRow(await ListedAsync(processedNames[i], ""), processedRows[i]);
        }

        // Previous restore: an overwritten intray item's bytes come back, and the answer is its own-intray row.
        var restoreName = $"restore-{Guid.NewGuid():N}.txt";
        var davPassword = (await TestJson.Post(api, "/api/me/devices", E2EDevices.Any())).GetProperty("password").GetString()!;
        using var dav = _factory.CreateClient();
        async Task DavPutAsync(string content)
        {
            using var put = new HttpRequestMessage(HttpMethod.Put, $"/webdav/IntrayRowsUser/Intray/{restoreName}")
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(content)),
                Headers = { Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{davPassword}"))) },
            };
            (await dav.SendAsync(put)).EnsureSuccessStatusCode();
        }

        await DavPutAsync("first bytes");
        await DavPutAsync("second bytes");
        var restored = await TestJson.Post(api, $"/api/intray/previous/{restoreName}/restore", new { });
        AssertSameIntrayRow(await ListedAsync(restoreName, ""), restored);
    }

    private static byte[] Pdf(params int[] pageWidths)
    {
        var builder = new PdfDocumentBuilder();
        foreach (var width in pageWidths)
        {
            builder.AddPage(width, 800);
        }

        return builder.Build();
    }

    // The presigned download href carries a signature and expiry that differ per call; everything else in the row
    // must be byte-for-byte what the listing returns.
    private static void AssertSameIntrayRow(JsonElement expected, JsonElement actual)
    {
        static string Shape(JsonElement row)
        {
            var clone = JsonNode.Parse(row.GetRawText())!.AsObject();
            if (clone["links"] is JsonArray links)
            {
                foreach (var link in links.OfType<JsonObject>())
                {
                    if (link["rel"]?.GetValue<string>() == "download")
                    {
                        link["href"] = "presigned";
                    }
                }
            }

            return clone.ToJsonString();
        }

        Assert.Equal(Shape(expected), Shape(actual));
    }

    private static async Task<JsonElement> ListedChildAsync(HttpClient api, Guid parentId, Guid childId) =>
        (await TestJson.Get(api, $"/api/documents/{parentId}/children")).GetProperty("children").EnumerateArray()
            .Single(c => c.GetProperty("id").GetGuid() == childId);

    private static async Task<string> ETagAsync(HttpClient api, string url)
    {
        using var response = await api.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return response.Headers.ETag!.Tag;
    }

    private static async Task<JsonElement> PutWithIfMatchAsync(HttpClient api, string url, string etag, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await TestJson.Read(await api.SendAsync(request));
    }

    private static void AssertSameRow(JsonElement expected, JsonElement actual) =>
        Assert.Equal(expected.GetRawText(), actual.GetRawText());
}
