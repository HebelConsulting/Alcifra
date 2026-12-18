using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Localization;

namespace Alcifra.UnitTests.ApiClient;

// #2472: a notification's system tokens travel through the offline copy and its responder, so a row kept on the
// device resolves in the reader's language as the live one does; an older copy without them falls back to the
// stored English title/body.
public sealed class OfflineNotificationTextTests
{
    private static readonly Guid Root = Guid.NewGuid();
    private static readonly Guid WithTokens = Guid.NewGuid();
    private static readonly Guid WithoutTokens = Guid.NewGuid();

    private static byte[] Archive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }

            Entry("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, root = new { documentId = Root, name = "Archive" } }));
            Entry("tree/documents.jsonl", JsonSerializer.Serialize(new { id = Root, parentId = (Guid?)null, name = "Archive" }));
            Entry("tree/notifications.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new
                {
                    id = WithTokens,
                    type = "ReviewAssigned",
                    title = "Review requested",
                    body = "You've been asked to review 'Vertrag'.",
                    documentId = (Guid?)null,
                    createdAt = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero),
                    isRead = false,
                    systemTitleToken = "{notification.review-requested}",
                    systemBodyToken = "{notification.review-requested.body}",
                    systemArguments = new[] { new { name = "documentName", value = "Vertrag" } },
                }),
                JsonSerializer.Serialize(new
                {
                    id = WithoutTokens,
                    type = "ModuleSignal",
                    title = "Old row",
                    body = "Stored English",
                    documentId = (Guid?)null,
                    createdAt = new DateTimeOffset(2026, 12, 17, 09, 0, 0, TimeSpan.Zero),
                    isRead = true,
                })));
        }

        return buffer.ToArray();
    }

    [Fact]
    public async Task The_offline_responder_serves_stored_system_tokens_and_the_shared_parser_resolves_them()
    {
        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(Archive()));
        var core = ApiCore.FromArchive(new OfflineResponder(archive));

        var list = await new NotificationsClient(core).GetNotificationsAsync();

        var resolved = list.Items.Single(n => n.Id == WithTokens);
        Assert.Equal("{notification.review-requested}", resolved.SystemTitleToken);
        Assert.Equal("{notification.review-requested.body}", resolved.SystemBodyToken);
        Assert.Equal("Vertrag", resolved.SystemArguments!["documentName"]);
        var german = GetCultureInfo("de");
        Assert.Equal(Strings.Get("NotifReviewRequested", german), resolved.ResolvedTitle(k => Strings.Get(k, german)));
        Assert.Equal(string.Format(german, Strings.Get("NotifReviewRequestedBody", german), "Vertrag"), resolved.ResolvedBody(k => Strings.Get(k, german)));

        var old = list.Items.Single(n => n.Id == WithoutTokens);
        Assert.Null(old.SystemTitleToken);
        Assert.Null(old.SystemArguments);
        Assert.Equal("Old row", old.ResolvedTitle(k => Strings.Get(k, german)));
        Assert.Equal("Stored English", old.ResolvedBody(k => Strings.Get(k, german)));
    }

    [Fact]
    public async Task Cached_notifications_keep_their_tokens_through_a_merge()
    {
        var directory = Directory.CreateTempSubdirectory("offline-notification-text-").FullName;
        try
        {
            var merger = await ArchiveMerger.OpenAsync(directory, "Offline copies", (_, bytes) => bytes,
                (_, bytes, _) => Task.FromResult(bytes));
            merger.PutNotifications([
                new CachedNotification(WithTokens, "ReviewAssigned", "Review requested", "You've been asked to review 'Vertrag'.",
                    null, new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero), IsRead: false,
                    SystemTitleToken: "{notification.review-requested}", SystemBodyToken: "{notification.review-requested.body}",
                    SystemArguments: new Dictionary<string, string> { ["documentName"] = "Vertrag" }),
                new CachedNotification(WithoutTokens, "ModuleSignal", "Old row", "Stored English",
                    null, new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero), IsRead: true),
            ]);
            merger.Flush();

            var reopened = await OfflineArchive.OpenAsync(new DirectoryArchiveStorage(directory));
            var kept = Assert.Single(reopened.Notifications!, n => n.Id == WithTokens);
            Assert.Equal("{notification.review-requested}", kept.SystemTitleToken);
            Assert.Equal("{notification.review-requested.body}", kept.SystemBodyToken);
            Assert.Equal("Vertrag", kept.SystemArguments!["documentName"]);
            var old = reopened.Notifications!.Single(n => n.Id == WithoutTokens);
            Assert.Null(old.SystemTitleToken);
            Assert.Null(old.SystemArguments);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static CultureInfo GetCultureInfo(string name) => CultureInfo.GetCultureInfo(name);
}
