using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.Domain.Masks;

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
