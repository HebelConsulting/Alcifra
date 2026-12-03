using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Contacts and Calendar offline (#385 walk, owner 2026-12-03): address books and calendars ARE documents (typed
// folders, ADR 0619), so the copy already keeps them — the responder maps the server's own DAV listing and its
// entries onto the archive in the shapes the shared client parses. This walks both through the client.
[Collection(ApiClientSettingsCollection.Name)]
public sealed class OfflineResponderDavTests : ApiClientSettingsTest
{
    private static readonly Guid Root = Guid.NewGuid();
    private static readonly Guid Book = Guid.NewGuid();
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Cal = Guid.NewGuid();
    private static readonly Guid Standup = Guid.NewGuid();
    private static readonly Guid BookMask = Guid.NewGuid();
    private static readonly Guid CalMask = Guid.NewGuid();
    private static readonly Guid ContactMask = Guid.NewGuid();
    private static readonly Guid AppointmentMask = Guid.NewGuid();
    private static readonly Guid FullNameField = Guid.NewGuid();
    private static readonly Guid EmailField = Guid.NewGuid();
    private static readonly Guid OrganizationField = Guid.NewGuid();
    private static readonly Guid StartField = Guid.NewGuid();
    private static readonly Guid EndField = Guid.NewGuid();
    private static readonly Guid LocationField = Guid.NewGuid();

    [Fact]
    public async Task The_shared_client_lists_books_and_calendars_and_their_entries()
    {
        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(DavArchive())));
        var dav = new DavCollectionsClient(core, new ProfileClient(core));

        // Address books: one, with the contacts rel; the contact carries its index fields.
        var books = await dav.ListAsync("addressbook");
        var book = Assert.Single(books);
        Assert.Equal("Family", book.Name);
        // Parent-qualified, as the server sends it (DavCollectionsController's ParentQualifiedName, ADR 0619): the
        // tabs' pane shows where a collection lives — a bare name left the pane without its parents (owner's walk,
        // 2026-12-03).
        Assert.Equal("Archive / Family", book.DisplayName);
        Assert.Equal("addressbook", book.Kind);
        Assert.False(book.Writable);
        Assert.False(book.CanCreateEntries);
        var contacts = await dav.ListEntriesAsync(book.Href("contacts")!);
        var alice = Assert.Single(contacts);
        Assert.Equal("Alice", alice.Name);
        Assert.Equal("Alice Wonder", alice.FullName);
        Assert.Equal("alice@example.org", alice.Email);
        Assert.Equal("ACME", alice.Organization);

        // Calendars: one, with the appointments rel; the appointment carries its times verbatim.
        var calendars = await dav.ListAsync("calendar");
        var calendar = Assert.Single(calendars);
        Assert.Equal("Team", calendar.Name);
        Assert.Equal("calendar", calendar.Kind);
        var appointments = await dav.ListEntriesAsync(calendar.Href("appointments")!);
        var standup = Assert.Single(appointments);
        Assert.Equal("Standup", standup.Name);
        Assert.Equal("2026-12-03T09:30:00+01:00", standup.Start);
        Assert.Equal("Room 1", standup.Location);
        Assert.False(standup.AllDay);
    }

    [Fact]
    public async Task A_contact_and_an_appointment_open_their_typed_cards()
    {
        // #2587: the server advertises the typed card on a contact's and an appointment's detail, and the editors
        // follow it (StructuredEditorClient.ReadAsync). The copy advertised none, so a row in the address book or
        // the calendar opened NOTHING (owner's tablet walk, 2026-12-03). The card is what the fields the copy keeps
        // say: the name split at its first space, one work e-mail, one mobile number, the stored times verbatim.
        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(DavArchive())));
        var editor = new StructuredEditorClient(core, new DocumentsClient(core, () => throw new InvalidOperationException("no reminders offline")));

        var contact = await editor.ReadAsync($"/offline/documents/{Alice}", "contact-card", ContactCard.From);
        Assert.NotNull(contact);
        Assert.False(contact.CanEdit);
        Assert.Equal("Alice Wonder", contact.Value.StoredFormattedName);
        Assert.Equal("Alice", contact.Value.GivenName);
        Assert.Equal("Wonder", contact.Value.FamilyName);
        Assert.Equal("ACME", contact.Value.Organization);
        var email = Assert.Single(contact.Value.Emails);
        Assert.Equal("alice@example.org", email.Value);
        Assert.Equal("work", email.Type);

        var appointment = await editor.ReadAsync($"/offline/documents/{Standup}", "appointment-card", AppointmentCard.From);
        Assert.NotNull(appointment);
        Assert.False(appointment.CanEdit);
        Assert.Equal("Standup", appointment.Value.Summary);
        Assert.Equal("Room 1", appointment.Value.Location);
        Assert.False(appointment.Value.IsAllDay);
        // The same INSTANT, in the test machine's zone: AppointmentCard.Parse reads the ISO text with
        // DateTimeStyles.None, so a date-with-offset lands as local time — asserting a bare DateTime made the test
        // pass in Zurich and fail on the UTC runner.
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T09:30:00+01:00", CultureInfo.InvariantCulture).LocalDateTime, appointment.Value.Start);

        // The rel is the MASK's, not every document's: an address book or an ordinary folder offers no card.
        var book = await new DocumentsClient(core, () => throw new InvalidOperationException("no reminders offline")).GetDocumentLinksAsync($"/offline/documents/{Book}");
        Assert.Null(book.Href("contact-card"));
        Assert.Null(book.Href("appointment-card"));
    }

    [Fact]
    public async Task A_copy_without_books_or_calendars_offers_no_dav_listing()
    {
        using var client = new HttpClient(new OfflineResponder(await OpenAsync(DavArchive(withCollections: false)))) { BaseAddress = new Uri(OfflineAddress.Root) };
        using var me = await client.GetAsync("api/../offline/me");
        var json = await me.Content.ReadAsStringAsync();
        Assert.DoesNotContain("davCollections", json);
    }

    private static Task<OfflineArchive> OpenAsync(byte[] zip) => OfflineArchive.OpenAsync(new ZipArchiveStorage(zip));

    private static byte[] DavArchive(bool withCollections = true)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Write(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(text);
            }

            Write("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, name = "Offline copies", exportedAt = DateTimeOffset.UtcNow }));
            var documents = new List<object> { new { id = Root, parentId = (Guid?)null, name = "Archive" } };
            var indexData = new List<object>();
            if (withCollections)
            {
                documents.Add(new { id = Book, parentId = (Guid?)Root, name = "Family", maskVersionId = (Guid?)BookMask });
                documents.Add(new { id = Alice, parentId = (Guid?)Book, name = "Alice", maskVersionId = (Guid?)ContactMask });
                documents.Add(new { id = Cal, parentId = (Guid?)Root, name = "Team", maskVersionId = (Guid?)CalMask });
                documents.Add(new { id = Standup, parentId = (Guid?)Cal, name = "Standup", maskVersionId = (Guid?)AppointmentMask });
                indexData.Add(new { documentId = Alice, fieldDefinitionId = FullNameField, value = "Alice Wonder", ordinal = 0 });
                indexData.Add(new { documentId = Alice, fieldDefinitionId = EmailField, value = "alice@example.org", ordinal = 1 });
                indexData.Add(new { documentId = Alice, fieldDefinitionId = OrganizationField, value = "ACME", ordinal = 2 });
                indexData.Add(new { documentId = Standup, fieldDefinitionId = StartField, value = "2026-12-03T09:30:00+01:00", ordinal = 0 });
                indexData.Add(new { documentId = Standup, fieldDefinitionId = EndField, value = "2026-12-03T10:00:00+01:00", ordinal = 1 });
                indexData.Add(new { documentId = Standup, fieldDefinitionId = LocationField, value = "Room 1", ordinal = 2 });
            }

            Write("tree/documents.jsonl", string.Join('\n', documents.Select(d => JsonSerializer.Serialize(d))));
            Write("masks/masks.json", JsonSerializer.Serialize(new object[]
            {
                new { version = new { maskVersionId = BookMask, name = "Addressbook" }, fields = Array.Empty<object>() },
                new { version = new { maskVersionId = CalMask, name = "Calendar" }, fields = Array.Empty<object>() },
                new
                {
                    version = new { maskVersionId = ContactMask, name = "Contact" },
                    fields = new object[]
                    {
                        new { fieldDefinitionId = FullNameField, name = "Full name", dataType = 0 },
                        new { fieldDefinitionId = EmailField, name = "Email", dataType = 0 },
                        new { fieldDefinitionId = OrganizationField, name = "Organization", dataType = 0 },
                    },
                },
                new
                {
                    version = new { maskVersionId = AppointmentMask, name = "Appointment" },
                    fields = new object[]
                    {
                        new { fieldDefinitionId = StartField, name = "Start", dataType = 0 },
                        new { fieldDefinitionId = EndField, name = "End", dataType = 0 },
                        new { fieldDefinitionId = LocationField, name = "Location", dataType = 0 },
                    },
                },
            }));
            Write("tree/index-data.jsonl", string.Join('\n', indexData.Select(x => JsonSerializer.Serialize(x))));
            Write("tree/versions.jsonl", string.Empty);
        }

        return buffer.ToArray();
    }
}
