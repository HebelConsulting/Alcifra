using System.Net;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Server-staged pending sync (ADR 1230 slice 6, ADR 1245): the shared client builds a self-contained journal fragment
// from unresolved entries plus their transitive dependency closure, and lists, reads and discards pending batches by
// following the advertised root and self rels (never composing a path).
[Collection(ApiClientSettingsCollection.Name)]
public sealed class OfflinePendingSyncTests : ApiClientSettingsTest
{
    [Fact]
    public void Fragment_compacts_unresolved_entries_with_their_transitive_dependencies()
    {
        var documentId = Guid.NewGuid();
        var entries = new List<SyncJournalEntry>();
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewDocument,
            new SyncJournalTarget(DocumentId: documentId, ParentId: Guid.NewGuid()), null,
            new NewDocumentPayload("Pending document"), authoredAt: DateTimeOffset.UtcNow));
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
            new SyncJournalTarget(DocumentId: documentId),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "p")),
            new TagPayload("p"), dependencies: [1], authoredAt: DateTimeOffset.UtcNow.AddSeconds(1)));
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
            new SyncJournalTarget(DocumentId: documentId, ChatMessageId: Guid.NewGuid()),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
            new ChatMessagePayload("unresolved"), dependencies: [2], authoredAt: DateTimeOffset.UtcNow.AddSeconds(2)));
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
            new SyncJournalTarget(DocumentId: documentId),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "independent")),
            new TagPayload("independent"), authoredAt: DateTimeOffset.UtcNow.AddSeconds(3)));

        var fragment = OfflinePendingSyncClient.BuildFragment(entries, [entries[2].IdempotencyKey]);

        Assert.Equal(3, fragment.Count);
        Assert.Equal([1L, 2L, 3L], fragment.Select(f => f.Entry.Sequence));
        Assert.Equal([false, false, true], fragment.Select(f => f.Unresolved));
        Assert.Equal([2L], fragment[2].Entry.Dependencies);
        Assert.Equal(entries[2].IdempotencyKey, fragment[2].Entry.IdempotencyKey);
        Assert.DoesNotContain(fragment, f => f.Entry.IdempotencyKey == entries[3].IdempotencyKey);
        SyncJournal.Validate([.. fragment.Select(f => f.Entry)]);

        Assert.Throws<OfflineSyncClientException>(() =>
            OfflinePendingSyncClient.BuildFragment(entries, [Guid.NewGuid()]));
        Assert.Throws<OfflineSyncClientException>(() =>
            OfflinePendingSyncClient.BuildFragment(entries, []));
    }

    [Fact]
    public async Task List_follows_the_new_pending_root_rel_and_parses_every_batch_field()
    {
        var batchId = Guid.CreateVersion7();
        var journalId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
        var updated = new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero);
        var expires = new DateTimeOffset(2027, 1, 20, 9, 30, 0, TimeSpan.Zero);
        var handler = new FakeHandler(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/api") => FakeHandler.Json("""{"links":[{"rel":"offlineSyncPendingBatches","href":"/api/offline-sync/pending-batches"}]}"""),
            ("GET", "/api/offline-sync/pending-batches") => FakeHandler.Json(JsonSerializer.Serialize(new
            {
                batches = new[]
                {
                    new
                    {
                        batchId,
                        journalId,
                        deviceId,
                        deviceName = "Pixel",
                        entriesHash = new string('a', 64),
                        createdAt = created,
                        updatedAt = updated,
                        expiresAt = expires,
                        entryCount = 3,
                        unresolvedCount = 1,
                        blobCount = 2,
                        links = new[] { new { rel = "self", href = "/api/offline-sync/pending-batches/custom/one", method = "GET" } },
                    },
                },
                links = Array.Empty<object>(),
            })),
            _ => FakeHandler.Json("{}", HttpStatusCode.NotFound),
        });
        var client = new OfflinePendingSyncClient(Core(handler));

        var batches = await client.ListAsync();

        var batch = Assert.Single(batches);
        Assert.Equal(batchId, batch.BatchId);
        Assert.Equal(journalId, batch.JournalId);
        Assert.Equal(deviceId, batch.DeviceId);
        Assert.Equal("Pixel", batch.DeviceName);
        Assert.Equal(new string('a', 64), batch.EntriesHash);
        Assert.Equal(created, batch.CreatedAt);
        Assert.Equal(updated, batch.UpdatedAt);
        Assert.Equal(expires, batch.ExpiresAt);
        Assert.Equal(3, batch.EntryCount);
        Assert.Equal(1, batch.UnresolvedCount);
        Assert.Equal(2, batch.BlobCount);
        Assert.True(batch.HasUnresolved);
        Assert.Equal("api/offline-sync/pending-batches/custom/one", batch.SelfHref);
        Assert.Equal(
            [("GET", "/api"), ("GET", "/api/offline-sync/pending-batches")],
            handler.Requests.Select(r => (r.Method.Method, r.Uri.AbsolutePath)));
    }

    [Fact]
    public async Task List_falls_back_to_the_original_pending_root_rel_alias()
    {
        var handler = new FakeHandler(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/api") => FakeHandler.Json("""{"links":[{"rel":"offlinePendingBatches","href":"/api/offline-sync/pending-batches"}]}"""),
            ("GET", "/api/offline-sync/pending-batches") => FakeHandler.Json("""{"batches":[],"links":[]}"""),
            _ => FakeHandler.Json("{}", HttpStatusCode.NotFound),
        });
        var client = new OfflinePendingSyncClient(Core(handler));

        Assert.Empty(await client.ListAsync());
        Assert.Contains(handler.Requests, r => r.Uri.AbsolutePath == "/api/offline-sync/pending-batches");
    }

    [Fact]
    public async Task Get_follows_the_advertised_self_href_and_parses_entries_and_blobs()
    {
        var documentId = Guid.NewGuid();
        var journal = new List<SyncJournalEntry>();
        var entry = SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: documentId),
            new SyncJournalBase(DocumentEtag: "\"etag\""), new RenamePayload("New name"));
        var entryJson = SyncJournal.SerializeEntry(entry);
        var batchId = Guid.CreateVersion7();
        var handler = new FakeHandler(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/api/custom/batches/42") => FakeHandler.Json(JsonSerializer.Serialize(new
            {
                batchId,
                journalId = Guid.NewGuid(),
                deviceId = Guid.NewGuid(),
                deviceName = "Phone",
                entriesHash = new string('b', 64),
                createdAt = "2026-12-20T08:00:00+00:00",
                updatedAt = "2026-12-20T09:00:00+00:00",
                expiresAt = "2027-01-19T09:00:00+00:00",
                entries = new[]
                {
                    new
                    {
                        sequence = 1L,
                        idempotencyKey = entry.IdempotencyKey,
                        operation = (int)SyncOperationKind.Rename,
                        unresolved = true,
                        entryHash = entry.Hash,
                        entryJson,
                    },
                },
                blobs = new[]
                {
                    new
                    {
                        sha256 = new string('c', 64),
                        sizeBytes = 12L,
                        contentType = "text/plain",
                        @sealed = false,
                        uploadedAt = "2026-12-20T08:05:00+00:00",
                        downloadUrl = "https://storage.test/blob",
                        links = new[] { new { rel = "self", href = "/api/blob/self", method = "GET" } },
                    },
                },
                links = new[] { new { rel = "self", href = "/api/custom/batches/42", method = "GET" } },
            })),
            _ => FakeHandler.Json("{}", HttpStatusCode.NotFound),
        });
        var client = new OfflinePendingSyncClient(Core(handler));

        var state = await client.GetAsync("/api/custom/batches/42");

        Assert.Equal(batchId, state.BatchId);
        Assert.Equal("Phone", state.DeviceName);
        var parsed = Assert.Single(state.Entries);
        Assert.Equal(1, parsed.Sequence);
        Assert.Equal(entry.IdempotencyKey, parsed.IdempotencyKey);
        Assert.Equal((int)SyncOperationKind.Rename, parsed.Operation);
        Assert.True(parsed.Unresolved);
        Assert.Equal("New name", SyncJournal.PayloadOf<RenamePayload>(parsed.Entry()).Name);
        var blob = Assert.Single(state.Blobs);
        Assert.Equal(new string('c', 64), blob.Sha256);
        Assert.Equal(12, blob.SizeBytes);
        Assert.NotNull(blob.UploadedAt);
        Assert.Null(blob.UploadUrl);
        Assert.Equal("https://storage.test/blob", blob.DownloadUrl);
        Assert.Equal([("GET", "/api/custom/batches/42")], handler.Requests.Select(r => (r.Method.Method, r.Uri.AbsolutePath)));
    }

    [Fact]
    public async Task Discard_sends_delete_to_the_advertised_self_href()
    {
        var batchId = Guid.CreateVersion7();
        var handler = new FakeHandler(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("DELETE", "/api/custom/batches/42") => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => FakeHandler.Json("{}", HttpStatusCode.NotFound),
        });
        var client = new OfflinePendingSyncClient(Core(handler));
        var summary = new OfflinePendingBatchSummary(batchId, Guid.NewGuid(), Guid.NewGuid(), "Phone",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30), 1, 1, 0,
            "/api/custom/batches/42");

        await client.DiscardAsync(summary);

        Assert.Equal([("DELETE", "/api/custom/batches/42")], handler.Requests.Select(r => (r.Method.Method, r.Uri.AbsolutePath)));
    }

    [Fact]
    public async Task Pending_batch_session_materialises_the_fragment_and_discards_once_nothing_remains()
    {
        var directory = Directory.CreateTempSubdirectory("pending-session-").FullName;
        try
        {
            var documentId = Guid.NewGuid();
            var journal = new List<SyncJournalEntry>();
            var entry = SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.Rename,
                new SyncJournalTarget(DocumentId: documentId),
                new SyncJournalBase(DocumentEtag: "\"etag\""), new RenamePayload("New name"));
            var batchId = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            var state = new OfflinePendingBatchState(batchId, Guid.NewGuid(), Guid.NewGuid(), "Phone", new string('a', 64),
                now, now, now.AddDays(30),
                [new OfflinePendingEntryState(1, entry.IdempotencyKey, (int)SyncOperationKind.Rename, true, entry.Hash ?? string.Empty, SyncJournal.SerializeEntry(entry))],
                [], "/api/custom/batches/42");
            var handler = new FakeHandler(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("DELETE", "/api/custom/batches/42") => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => FakeHandler.Json("{}", HttpStatusCode.NotFound),
            });
            var core = Core(handler);
            var pending = new OfflinePendingSyncClient(core);
            var session = await OfflinePendingBatchSession.OpenAsync(pending, state, directory);

            var rows = await session.ListAsync();
            var row = Assert.Single(rows.Rows);
            Assert.Equal("New name", row.NewValue);
            Assert.Equal("pending", row.State);

            await session.KeepServerAsync(entry.IdempotencyKey);
            Assert.Empty((await session.ListAsync()).Rows);

            var applied = await session.ApplyAsync(new TestOfflineSigningKey(null!, Guid.NewGuid()), core);
            Assert.True(applied.Completed);
            Assert.Equal([("DELETE", "/api/custom/batches/42")], handler.Requests.Select(r => (r.Method.Method, r.Uri.AbsolutePath)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ApiCore Core(FakeHandler handler) =>
        ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });
}
