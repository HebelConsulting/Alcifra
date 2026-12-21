using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// The overlay working store (ADR 1230): an archive or cache snapshot becomes an immutable base beside a hash-chained
// local journal; a refresh updates only server-current, leaving the base, pending journal entries and local blobs
// untouched. The original archive bytes are never modified.
public sealed class OfflineWorkingStoreTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid RootId = Guid.NewGuid();
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid VersionId = Guid.NewGuid();
    private static readonly Guid FieldId = Guid.NewGuid();

    private static byte[] Snapshot(string documentName, string etag, string content, bool canEditIndexData = true)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            void PutBytes(string path, byte[] bytes)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(bytes);
            }

            Put("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                exportedAt = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero),
                offline = true,
                root = new { documentId = RootId, name = "Archive" },
            }));
            Put("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = RootId, parentId = (Guid?)null, name = "Repo" }),
                JsonSerializer.Serialize(new { id = DocumentId, parentId = RootId, name = documentName })) + "\n");
            Put("tree/versions.jsonl", JsonSerializer.Serialize(new
            {
                id = VersionId,
                documentId = DocumentId,
                versionNumber = 1,
                documentDate = "2026-12-01",
                filedAt = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
                sha256 = sha,
                blobRef = sha,
                fileExtension = ".txt",
            }) + "\n");
            Put("sync/source.json", JsonSerializer.Serialize(new
            {
                apiRoot = "https://api.test",
                tenantId = TenantId,
                exportedAt = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero),
            }));
            Put("sync/tags.jsonl", JsonSerializer.Serialize(new
            {
                documentId = DocumentId,
                etag,
                currentVersionId = VersionId,
                versions = new[] { new { id = VersionId, versionNumber = 1, sha256 = sha } },
            }) + "\n");
            Put("sync/capabilities.jsonl", JsonSerializer.Serialize(new
            {
                documentId = DocumentId,
                canSee = true,
                canReadContent = true,
                canEditContent = true,
                canEditIndexData,
                canAnnotate = true,
                canDelete = false,
                canMove = true,
                canCreateSubItems = false,
                canCreateChildren = false,
                canManagePermissions = false,
            }) + "\n");
            Put("sync/journal.jsonl", string.Empty);
            PutBytes($"blobs/{sha}", Encoding.UTF8.GetBytes(content));
        }

        return buffer.ToArray();
    }

    private static string DirectoryName(string prefix) => Directory.CreateTempSubdirectory(prefix).FullName;

    private static async Task<string> ReadTextAsync(IArchiveStorage storage, string path) =>
        Encoding.UTF8.GetString((await storage.ReadAsync(path))!);

    [Fact]
    public async Task A_working_store_keeps_the_archive_base_and_journal_across_a_refresh()
    {
        var directory = DirectoryName("working-store-");
        try
        {
            var original = Snapshot("Report", "\"etag-old\"", "original content");
            var archiveBytes = original.ToArray();
            var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(original), directory, "Road copy");

            Assert.False(store.HasServerCurrent);
            var baseMetadata = await SyncMetadata.ReadAsync(store.Base);
            Assert.Equal("https://api.test", baseMetadata.Source!.ApiRoot);
            Assert.Equal("\"etag-old\"", baseMetadata.TagFor(DocumentId)!.ETag);
            Assert.Equal(VersionId, baseMetadata.TagFor(DocumentId)!.CurrentVersionId);
            Assert.True(baseMetadata.CapabilityFor(DocumentId)!.CanEditIndexData);
            Assert.Empty(await store.ReadJournalAsync());
            Assert.Contains("Report", await ReadTextAsync(store.Base, "tree/documents.jsonl"), StringComparison.Ordinal);
            Assert.Equal(archiveBytes, original);

            var authored = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
            var first = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: DocumentId, FieldDefinitionId: FieldId),
                new SyncJournalBase("\"etag-old\"", VersionId, new string('a', 64)),
                new IndexFieldPayload(["new value"]), authoredAt: authored);
            var messageId = Guid.NewGuid();
            var second = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                new SyncJournalTarget(DocumentId: DocumentId, ChatMessageId: messageId), null,
                new ChatMessagePayload("note"), dependencies: [1], authoredAt: authored.AddMinutes(1));

            Assert.Equal(1, first.Sequence);
            Assert.Null(first.PreviousHash);
            Assert.Equal(64, first.Hash!.Length);
            Assert.Equal(2, second.Sequence);
            Assert.Equal(first.Hash, second.PreviousHash);
            var localSha = await store.PutLocalBlobAsync(Encoding.UTF8.GetBytes("new content"));
            Assert.Equal("new content", Encoding.UTF8.GetString((await store.ReadLocalBlobAsync(localSha))!));

            await store.RefreshAsync(new ZipArchiveStorage(Snapshot("Renamed", "\"etag-new\"", "server content")));

            Assert.True(store.HasServerCurrent);
            var currentMetadata = await SyncMetadata.ReadAsync(store.ServerCurrent);
            Assert.Equal("\"etag-new\"", currentMetadata.TagFor(DocumentId)!.ETag);
            Assert.Contains("Renamed", await ReadTextAsync(store.ServerCurrent, "tree/documents.jsonl"), StringComparison.Ordinal);
            var baseAfter = await SyncMetadata.ReadAsync(store.Base);
            Assert.Equal("\"etag-old\"", baseAfter.TagFor(DocumentId)!.ETag);
            Assert.Contains("Report", await ReadTextAsync(store.Base, "tree/documents.jsonl"), StringComparison.Ordinal);
            Assert.DoesNotContain("Renamed", await ReadTextAsync(store.Base, "tree/documents.jsonl"), StringComparison.Ordinal);
            Assert.Equal([first.Hash, second.Hash], (await store.ReadJournalAsync()).Select(e => e.Hash));
            Assert.Equal("new content", Encoding.UTF8.GetString((await store.ReadLocalBlobAsync(localSha))!));
            Assert.Equal(archiveBytes, original);

            var reopened = await OfflineWorkingStore.OpenAsync(directory);
            Assert.Equal(2, (await reopened.ReadJournalAsync()).Count);
            Assert.Equal("new content", Encoding.UTF8.GetString((await reopened.ReadLocalBlobAsync(localSha))!));
            var reused = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(Snapshot("Ignored", "\"etag-ignored\"", "ignored")), directory, "Road copy");
            Assert.Equal("\"etag-old\"", (await SyncMetadata.ReadAsync(reused.Base)).TagFor(DocumentId)!.ETag);
            Assert.Equal(2, (await reused.ReadJournalAsync()).Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Journal_id_is_stable_across_reopens_and_generated_for_an_older_store()
    {
        var directory = DirectoryName("journal-id-");
        try
        {
            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(Snapshot("Report", "\"etag-old\"", "content")), directory, "Road copy");
            Assert.NotEqual(Guid.Empty, store.JournalId);
            Assert.Equal(store.JournalId, (await OfflineWorkingStore.OpenAsync(directory)).JournalId);

            // A store written before the journal id existed gains one once, and keeps it.
            var metadataPath = Path.Combine(directory, "store.json");
            var legacy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(await File.ReadAllTextAsync(metadataPath))!;
            File.WriteAllText(metadataPath, JsonSerializer.Serialize(
                legacy.Where(kv => kv.Key != "journalId").ToDictionary(kv => kv.Key, kv => kv.Value)));
            var upgraded = await OfflineWorkingStore.OpenAsync(directory);
            Assert.NotEqual(Guid.Empty, upgraded.JournalId);
            Assert.NotEqual(store.JournalId, upgraded.JournalId);
            Assert.Equal(upgraded.JournalId, (await OfflineWorkingStore.OpenAsync(directory)).JournalId);
            using var written = JsonDocument.Parse(await File.ReadAllTextAsync(metadataPath));
            Assert.Equal(upgraded.JournalId, written.RootElement.GetProperty("journalId").GetGuid());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Compacting_the_journal_removes_applied_entries_and_rebuilds_the_pending_chain()
    {
        var directory = DirectoryName("compact-");
        try
        {
            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(Snapshot("Report", "\"etag-old\"", "content")), directory, "Road copy");
            var one = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: DocumentId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "one")),
                new TagPayload("one"));
            var two = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: DocumentId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "two")),
                new TagPayload("two"), dependencies: [one.Sequence]);
            var three = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: DocumentId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "three")),
                new TagPayload("three"), dependencies: [two.Sequence]);

            var rebuilt = await store.CompactJournalAsync([one.IdempotencyKey]);

            Assert.Equal(2, rebuilt.Count);
            Assert.Equal([1L, 2L], rebuilt.Select(e => e.Sequence));
            Assert.Equal([two.IdempotencyKey, three.IdempotencyKey], rebuilt.Select(e => e.IdempotencyKey));
            Assert.Null(rebuilt[0].PreviousHash);
            Assert.Empty(rebuilt[0].Dependencies);   // its dependency (entry 1) was applied
            Assert.Equal(rebuilt[0].Hash, rebuilt[1].PreviousHash);
            Assert.Equal([1L], rebuilt[1].Dependencies);   // old sequence 2 became the new sequence 1
            Assert.Equal(rebuilt.Select(e => e.Hash), (await store.ReadJournalAsync()).Select(e => e.Hash));
            SyncJournal.Validate(rebuilt);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_sealed_working_store_encrypts_every_file_and_still_reads_it_back()
    {
        var directory = DirectoryName("sealed-working-store-");
        try
        {
            var paths = new List<string>();
            byte[] Seal(string path, byte[] bytes)
            {
                lock (paths)
                {
                    paths.Add(path);
                }

                return bytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
            }

            Task<byte[]> Open(string path, byte[] bytes, CancellationToken cancellationToken) =>
                Task.FromResult(bytes.Select(b => (byte)(b ^ 0x5A)).ToArray());

            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(Snapshot("Report", "\"etag-old\"", "original content")), directory, "Sealed",
                Seal, Open);
            var first = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.Rename,
                new SyncJournalTarget(DocumentId: DocumentId), null, new RenamePayload("Renamed"));
            var localSha = await store.PutLocalBlobAsync([1, 2, 3]);
            await store.RefreshAsync(new ZipArchiveStorage(Snapshot("Renamed", "\"etag-new\"", "server content")));

            Assert.Contains("store.json", paths);
            Assert.Contains("base/manifest.json", paths);
            Assert.Contains("sync/journal.jsonl", paths);
            Assert.Contains($"blobs/{localSha}", paths);
            Assert.Contains("server-current/manifest.json", paths);

            var rawStore = File.ReadAllBytes(Path.Combine(directory, "store.json"));
            Assert.DoesNotContain("working-store", Encoding.UTF8.GetString(rawStore), StringComparison.Ordinal);
            var rawBase = File.ReadAllBytes(Path.Combine(directory, "base", "manifest.json"));
            Assert.DoesNotContain("Archive", Encoding.UTF8.GetString(rawBase), StringComparison.Ordinal);
            Assert.Contains("Report", await ReadTextAsync(store.Base, "tree/documents.jsonl"), StringComparison.Ordinal);
            Assert.Equal([first.Hash], (await store.ReadJournalAsync()).Select(e => e.Hash));

            var reopened = await OfflineWorkingStore.OpenAsync(directory, Seal, Open);
            Assert.Equal([first.Hash], (await reopened.ReadJournalAsync()).Select(e => e.Hash));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
