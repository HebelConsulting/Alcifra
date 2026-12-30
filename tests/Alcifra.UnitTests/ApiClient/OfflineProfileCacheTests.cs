using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;
using Alcifra.Localization;
using KeysEnvelopeOpener = Alcifra.Keys.Envelopes.EnvelopeOpener;
using KeysEnvelopeKey = Alcifra.Keys.Envelopes.IEnvelopeKey;

namespace Alcifra.UnitTests;

// The phone profile cache engine moved into Alcifra.ApiClient.Offline (#520) on the shared working-store layout: the
// sealed store key and file crypto of OfflineStoreCrypto, an OfflineWorkingStore whose server-current snapshot holds
// the merged export layout, and the v1 cache still readable through a one-time migration.
public sealed class OfflineProfileCacheTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("offline-profile-cache-").FullName;
    private readonly RsaKey _key = new();
    private int _cardAsked;

    public void Dispose()
    {
        _key.Dispose();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private OfflineCache Cache() => new(_directory, (envelopes, _) =>
    {
        _cardAsked++;
        return Task.FromResult<IReadOnlyList<byte[]>>([.. envelopes.Select(envelope => KeysEnvelopeOpener.Open(envelope, _key).Content)]);
    });

    private static X509Certificate2 Certificate(RsaKey key) => X509CertificateLoader.LoadCertificate(key.Certificate.RawData);

    private static readonly Guid Folder = Guid.NewGuid();
    private static readonly Guid Doc = Guid.NewGuid();
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("kept for the road");

    private static Task KeepAsync(OfflineCache cache) =>
        cache.KeepAsync(new KeptItem(
            Export: TestExports.Build(Doc, TestExports.Folder(Folder, null, "Contracts"), TestExports.Document(Doc, Folder, "Deal", Content)),
            Anchor: Doc));

    private static Task KeepEditableAsync(OfflineCache cache) =>
        cache.KeepAsync(new KeptItem(
            Export: TestExports.WithCapabilities(TestExports.Build(Doc,
                TestExports.Folder(Folder, null, "Contracts"), TestExports.Document(Doc, Folder, "Deal", Content))),
            Anchor: Doc));

    [Fact]
    public async Task Cached_copy_edits_are_journaled_in_the_working_store_and_served_by_the_archive()
    {
        var cache = Cache();
        cache.EnsureKeys([Certificate(_key)]);
        await KeepEditableAsync(cache);
        Assert.Equal(0, await cache.PendingEditCountAsync());

        await cache.WithEditSessionAsync(editor => editor.RenameAsync(Doc, "Deal revised"));

        Assert.Equal(1, await cache.PendingEditCountAsync());
        Assert.False(Directory.Exists(cache.LayoutDirectory));
        Assert.True(File.Exists(Path.Combine(_directory, "store", "base", "manifest.json")));
        var archive = await cache.ArchiveAsync();
        Assert.Equal("Deal revised", archive.Document(Doc)!.Name);
        var working = await cache.WorkingArchiveAsync();
        Assert.Equal("Deal revised", working.Document(Doc)!.Name);

        var reopened = Cache();
        reopened.EnsureKeys([Certificate(_key)]);
        Assert.Equal(1, await reopened.PendingEditCountAsync());
        var again = await reopened.ArchiveAsync();
        Assert.Equal("Deal revised", again.Document(Doc)!.Name);
    }

    [Fact]
    public async Task Promotion_in_document_mode_copies_the_cache_without_asking_for_the_card()
    {
        var cache = Cache();
        cache.Unlock = CacheUnlock.Document;
        cache.EnsureKeys([Certificate(_key)]);
        await KeepEditableAsync(cache);
        Assert.Equal(0, _cardAsked);

        await cache.WithEditSessionAsync(editor => editor.RenameAsync(Doc, "Deal revised"));

        Assert.Equal(1, _cardAsked);   // one unlock for the edit and promotion; content was copied sealed
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "store", "base", "blobs")));
    }

    [Fact]
    public async Task Discarding_pending_edits_returns_the_archive_to_the_base_snapshot()
    {
        var cache = Cache();
        cache.EnsureKeys([Certificate(_key)]);
        await KeepEditableAsync(cache);
        await cache.WithEditSessionAsync(editor => editor.RenameAsync(Doc, "Deal revised"));
        var sync = await cache.OpenSyncSessionAsync();
        var changes = await cache.WithKeyAsync(() => sync.ListChangesAsync());
        var row = Assert.Single(changes.Rows);
        Assert.Equal("Deal revised", row.NewValue);

        await cache.WithKeyAsync(() => sync.DiscardAsync(row.Entry.IdempotencyKey));

        Assert.Equal(0, await cache.PendingEditCountAsync());
        var archive = await cache.ArchiveAsync();
        Assert.Equal("Deal", archive.Document(Doc)!.Name);
    }

    [Fact]
    public async Task Writing_needs_no_card_and_a_session_asks_for_it_once()
    {
        var cache = Cache();
        cache.EnsureKeys([Certificate(_key)]);
        await KeepAsync(cache);
        Assert.Equal(0, _cardAsked);   // kept with the card away

        var blob = Directory.GetFiles(Path.Combine(cache.LayoutDirectory, "blobs")).Single();
        var raw = await File.ReadAllBytesAsync(blob);
        var path = $"blobs/{Path.GetFileName(blob)}";
        Assert.Equal(Content, await cache.OpenAsync(path, raw, CancellationToken.None));
        Assert.Equal(1, _cardAsked);
        Assert.Equal(Content, await cache.OpenAsync(path, raw, CancellationToken.None));
        Assert.Equal(1, _cardAsked);   // the session's key is open

        cache.Lock();
        Assert.Equal(Content, await cache.OpenAsync(path, raw, CancellationToken.None));
        Assert.Equal(2, _cardAsked);   // locked: asked again
    }

    [Fact]
    public async Task A_sealed_export_is_kept_as_it_arrived_and_opened_in_memory_with_one_pin()
    {
        var id = Guid.NewGuid();
        var certificate = Certificate(_key);
        var export = TestExports.Build(id, certificate, "SEALED-ONE", certificate, resealable: false,
            TestExports.Folder(Folder, null, "Contracts"), TestExports.Document(id, Folder, "Deal", Content));
        var cache = Cache();
        cache.EnsureKeys([certificate]);
        await cache.KeepAsync(new KeptItem(Export: export, Anchor: id));
        Assert.Equal(0, _cardAsked);

        var archive = await cache.ArchiveAsync();
        Assert.Equal(2, _cardAsked);   // the cache key and the sealed part in one open
        Assert.Contains(archive.Chat(id), m => m.Body.Contains("SEALED-ONE", StringComparison.Ordinal));
        Assert.Single(Directory.GetFiles(Path.Combine(cache.LayoutDirectory, "sealed")));
    }

    [Fact]
    public async Task A_strict_cache_export_shows_its_named_rows_and_edits_them_in_memory()
    {
        var certificate = Certificate(_key);
        var ids = TestExports.StrictCache(Folder, Doc, certificate);
        var cache = Cache();
        cache.EnsureKeys([certificate]);
        await cache.KeepAsync(new KeptItem(Export: ids.Bytes, Anchor: ids.DocumentId));

        var archive = await cache.ArchiveAsync();
        Assert.Equal("Contracts", archive.Document(Folder)!.Name);
        Assert.Equal("Deal", archive.Document(Doc)!.Name);
        Assert.Equal("Contract", archive.MaskName(archive.Document(Doc)!));
        Assert.Contains(archive.Fields(Doc), f => f.Name == "Amount" && f.Values.SequenceEqual(new[] { "sealed value" }));
        Assert.Contains("sealed-tag", archive.Tags(Doc));
        Assert.Contains(archive.Chat(Doc), m => m.Body == "sealed chat");
        Assert.Contains(archive.Annotations(ids.VersionId), a => a.Text == "sealed note");
        var principals = Encoding.UTF8.GetString((await archive.Storage.ReadAsync("principals/principals.json"))!);
        Assert.Contains("Anna Example", principals);
        var masks = Encoding.UTF8.GetString((await archive.Storage.ReadAsync("masks/masks.json"))!);
        Assert.Contains("Contract", masks);
        var labels = Encoding.UTF8.GetString((await archive.Storage.ReadAsync("labels/labels.json"))!);
        Assert.Contains("Internal", labels);

        await cache.WithEditSessionAsync(editor => editor.SaveDetailAsync(Doc, "Deal revised",
            [new OfflineIndexFieldEdit(ids.FieldDefinitionId, ["edited value"])], ["sealed-tag", "new-tag"]));
        await cache.WithEditSessionAsync(editor => editor.AddChatMessageAsync(Doc, "offline reply"));

        var edited = await cache.WorkingArchiveAsync();
        Assert.Equal("Deal revised", edited.Document(Doc)!.Name);
        Assert.Contains(edited.Fields(Doc), f => f.Name == "Amount" && f.Values.SequenceEqual(new[] { "edited value" }));
        Assert.Contains("sealed-tag", edited.Tags(Doc));
        Assert.Contains("new-tag", edited.Tags(Doc));
        Assert.Contains(edited.Chat(Doc), m => m.Body == "sealed chat");
        Assert.Contains(edited.Chat(Doc), m => m.Body == "offline reply");
    }

    [Fact]
    public async Task A_sync_applied_to_a_strict_cache_is_kept_in_the_base_advance_log_and_never_written_as_opened_rows()
    {
        var certificate = Certificate(_key);
        var ids = TestExports.StrictCache(Folder, Doc, certificate);
        var cache = Cache();
        cache.EnsureKeys([certificate]);
        await cache.KeepAsync(new KeptItem(Export: ids.Bytes, Anchor: ids.DocumentId));
        await cache.WithEditSessionAsync(editor => editor.RenameAsync(Doc, "Deal revised"));

        var sync = await cache.OpenSyncSessionAsync();
        var store = sync.Store;
        var changes = await cache.WithKeyAsync(() => sync.ListChangesAsync());
        var row = Assert.Single(changes.Rows);
        var author = new OfflineSnapshotAuthor(Guid.NewGuid(), "Anna Example");
        var applied = new OfflineSyncEntryState(row.Entry.Sequence, row.Entry.IdempotencyKey, (int)row.Entry.Operation,
            "applied", null, null, Doc, null, "\"etag-2\"", DateTimeOffset.UtcNow);
        await cache.WithKeyAsync(async () =>
        {
            await OfflineBaseAdvancer.AdvanceAsync(store, [(row.Entry, applied)], author);
            await store.CompactJournalAsync([row.Entry.IdempotencyKey]);
            await store.ClearServerCurrentAsync();
            return 0;
        });

        // The export's sealed part is still kept as it arrived; the applied rename lives only in the sealed advance log.
        var rawDocuments = Encoding.UTF8.GetString((await cache.WithKeyAsync(() => store.Base.ReadAsync("tree/documents.jsonl")))!);
        Assert.DoesNotContain("Deal revised", rawDocuments);
        Assert.DoesNotContain("\"name\":\"Deal\"", rawDocuments);
        Assert.Contains("\"name\":\"\"", rawDocuments);
        foreach (var hidden in new[] { "tree/index-data.jsonl", "tree/chat.jsonl", "tree/document-tags.jsonl", "sync/tags.jsonl", "sync/capabilities.jsonl" })
        {
            var bytes = await cache.WithKeyAsync(() => store.Base.ReadAsync(hidden));
            Assert.True(bytes is null || bytes.Length == 0, $"{hidden} must stay without opened rows in the raw base");
        }
        Assert.True(File.Exists(Path.Combine(_directory, "store", "base", "sealed", $"{ids.DocumentId:N}.p7m")));
        Assert.True(File.Exists(Path.Combine(_directory, "store", "sync", "base-advances")));

        var readable = await cache.WithKeyAsync(() => store.ReadableBaseAsync());
        var state = await OfflineSyncBaseState.OpenAsync(readable);
        Assert.Equal("\"etag-2\"", state.DocumentEtag(Doc));
        Assert.True(state.Metadata.CapabilityFor(Doc)!.CanEditIndexData);

        // A second edit after the advance is measured against the advanced base, and a second batch appends to the log.
        await cache.WithEditSessionAsync(editor => editor.SetIndexFieldAsync(Doc, ids.FieldDefinitionId, ["edited value"]));
        await cache.WithEditSessionAsync(editor => editor.SetTagsAsync(Doc, ["sealed-tag", "added-tag"]));
        var secondChanges = await cache.WithKeyAsync(() => sync.ListChangesAsync());
        Assert.Equal(2, secondChanges.Rows.Count);
        Assert.Equal("sealed value", secondChanges.Rows.Single(r => r.Entry.Operation == SyncOperationKind.IndexFieldSet).OldValue);
        await cache.WithKeyAsync(async () =>
        {
            await OfflineBaseAdvancer.AdvanceAsync(store,
                [.. secondChanges.Rows.Select(r => (r.Entry, new OfflineSyncEntryState(r.Entry.Sequence, r.Entry.IdempotencyKey,
                    (int)r.Entry.Operation, "applied", null, null, Doc, null, "\"etag-3\"", DateTimeOffset.UtcNow)))], author);
            await store.CompactJournalAsync([.. secondChanges.Rows.Select(r => r.Entry.IdempotencyKey)]);
            await store.ClearServerCurrentAsync();
            return 0;
        });

        var reopened = Cache();
        reopened.EnsureKeys([certificate]);
        var archive = await reopened.ArchiveAsync();
        Assert.Equal("Deal revised", archive.Document(Doc)!.Name);
        Assert.Contains(archive.Fields(Doc), f => f.Name == "Amount" && f.Values.SequenceEqual(new[] { "edited value" }));
        Assert.Contains("sealed-tag", archive.Tags(Doc));
        Assert.Contains("added-tag", archive.Tags(Doc));
        var afterSecond = await OfflineSyncBaseState.OpenAsync(await cache.WithKeyAsync(() => store.ReadableBaseAsync()));
        Assert.Equal("\"etag-3\"", afterSecond.DocumentEtag(Doc));
    }

    [Fact]
    public async Task A_strict_base_advance_applies_a_new_folder_document_and_delete_from_the_sealed_log()
    {
        var certificate = Certificate(_key);
        var ids = TestExports.StrictCache(Folder, Doc, certificate);
        var cache = Cache();
        cache.EnsureKeys([certificate]);
        await cache.KeepAsync(new KeptItem(Export: ids.Bytes, Anchor: ids.DocumentId));

        var folderEntry = (await cache.WithEditSessionAsync(editor => editor.CreateFolderAsync(Folder, "New folder"))).Changed.Single();
        var newFolderId = folderEntry.Target.DocumentId!.Value;
        var docEntry = (await cache.WithEditSessionAsync(editor => editor.CreateDocumentAsync(
            newFolderId, "Road note.txt", Encoding.UTF8.GetBytes("road bytes"), ".txt"))).Changed.Single();
        var newDocId = docEntry.Target.DocumentId!.Value;
        var newVersionId = docEntry.Target.VersionId!.Value;
        var deleteEntry = (await cache.WithEditSessionAsync(editor => editor.DeleteAsync(Doc))).Changed.Single();

        var sync = await cache.OpenSyncSessionAsync();
        var store = sync.Store;
        var changes = await cache.WithKeyAsync(() => sync.ListChangesAsync());
        Assert.Equal(3, changes.Rows.Count);
        var author = new OfflineSnapshotAuthor(Guid.NewGuid(), "Anna Example");
        OfflineSyncEntryState Result(SyncJournalEntry entry, Guid? documentId, Guid? serverEntityId, string? etag) =>
            new(entry.Sequence, entry.IdempotencyKey, (int)entry.Operation, "applied", null, null, documentId, serverEntityId, etag, DateTimeOffset.UtcNow);
        await cache.WithKeyAsync(async () =>
        {
            await OfflineBaseAdvancer.AdvanceAsync(store,
            [
                (folderEntry, Result(folderEntry, newFolderId, null, "\"etag-new-folder\"")),
                (docEntry, Result(docEntry, newDocId, newVersionId, "\"etag-new-doc\"")),
                (deleteEntry, Result(deleteEntry, Doc, null, null)),
            ], author);
            await store.CompactJournalAsync([folderEntry.IdempotencyKey, docEntry.IdempotencyKey, deleteEntry.IdempotencyKey]);
            await store.ClearServerCurrentAsync();
            return 0;
        });

        var reopened = Cache();
        reopened.EnsureKeys([certificate]);
        var archive = await reopened.ArchiveAsync();
        Assert.Null(archive.Document(Doc));
        Assert.Equal("New folder", archive.Document(newFolderId)!.Name);
        Assert.Equal("Road note.txt", archive.Document(newDocId)!.Name);
        Assert.Contains(archive.Versions(newDocId), v => v.Id == newVersionId);

        // The inherited capability makes the new folder editable against the advanced sealed base.
        await reopened.WithEditSessionAsync(editor => editor.RenameAsync(newFolderId, "New folder renamed"));
        var after = await reopened.WorkingArchiveAsync();
        Assert.Equal("New folder renamed", after.Document(newFolderId)!.Name);
    }

    [Fact]
    public async Task In_document_mode_every_content_read_asks_for_the_card()
    {
        var cache = Cache();
        cache.Unlock = CacheUnlock.Document;
        cache.EnsureKeys([Certificate(_key)]);
        await KeepAsync(cache);
        Assert.Equal(0, _cardAsked);

        var blob = Directory.GetFiles(Path.Combine(cache.LayoutDirectory, "blobs")).Single();
        var raw = await File.ReadAllBytesAsync(blob);
        var path = $"blobs/{Path.GetFileName(blob)}";
        Assert.Equal(Content, await cache.OpenAsync(path, raw, CancellationToken.None));
        Assert.Equal(Content, await cache.OpenAsync(path, raw, CancellationToken.None));
        Assert.Equal(2, _cardAsked);
    }

    [Fact]
    public async Task What_is_kept_while_locked_waits_in_the_journal_and_is_there_after_the_next_unlock()
    {
        var cache = Cache();
        cache.EnsureKeys([Certificate(_key)]);
        await KeepAsync(cache);
        var later = Guid.NewGuid();
        await cache.KeepAsync(new KeptItem(
            Export: TestExports.Build(later, TestExports.Folder(Folder, null, "Contracts"), TestExports.Document(later, Folder, "Addendum", Content)),
            Anchor: later));
        Assert.Equal(0, _cardAsked);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_directory, "store", "sync"), "kept-*"));

        var archive = await cache.ArchiveAsync();
        Assert.Equal(1, _cardAsked);
        Assert.NotNull(archive.Document(Doc));
        Assert.NotNull(archive.Document(later));
        Assert.Empty(Directory.GetFiles(Path.Combine(_directory, "store", "sync"), "kept-*"));
    }

    [Fact]
    public async Task The_bookkeeping_is_sealed_and_eviction_frees_the_content()
    {
        var cache = Cache();
        cache.EnsureKeys([Certificate(_key)]);
        var oldest = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await cache.WithKeyAsync(async () =>
        {
            var session = await cache.OpenSessionAsync();
            await session.ApplyAsync(new KeptItem(
                Export: TestExports.Build(oldest, TestExports.Folder(Folder, null, "Shelf"),
                    TestExports.Document(oldest, Folder, "old", RandomNumberGenerator.GetBytes(1024 * 1024))),
                Anchor: oldest), DateTimeOffset.UtcNow.AddDays(-2));
            await session.ApplyAsync(new KeptItem(
                Export: TestExports.Build(newer, TestExports.Folder(Folder, null, "Shelf"),
                    TestExports.Document(newer, Folder, "new", RandomNumberGenerator.GetBytes(1024 * 1024))),
                Anchor: newer), DateTimeOffset.UtcNow.AddDays(-1));
            Assert.Equal(1, await CacheRefresher.EvictAsync(session, limitMegabytes: 1));
            Assert.False(session.State.Documents.ContainsKey(oldest));
            Assert.True(session.State.Documents.ContainsKey(newer));
            await session.SaveAsync();
            return 0;
        });
        var statePath = Path.Combine(_directory, "store", "sync", CacheState.SyncStateName);
        Assert.DoesNotContain(oldest.ToString(), File.ReadAllText(statePath), StringComparison.OrdinalIgnoreCase);
        Assert.Single(Directory.GetFiles(Path.Combine(cache.LayoutDirectory, "blobs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_version_1_cache_is_readable_and_migrates_to_the_shared_working_store(bool earlierLabel)
    {
        var info = Encoding.ASCII.GetBytes(earlierLabel
            ? PersistedNames.MobileOfflineCacheV1EarlierLabel
            : PersistedNames.MobileOfflineCacheV1Label);
        var legacy = Certificate(_key);
        var (publicKey, privateKey) = OfflineCacheLegacyCrypto.NewKeyPair();
        var legacyLayout = Path.Combine(_directory, "layout");
        Directory.CreateDirectory(legacyLayout);
        await File.WriteAllTextAsync(Path.Combine(_directory, "certificates.pem"), legacy.ExportCertificatePem());
        await File.WriteAllBytesAsync(Path.Combine(_directory, "cache.pub"), publicKey);
        await File.WriteAllBytesAsync(Path.Combine(_directory, "cache.key.p7m"), OfflineCacheLegacyCrypto.SealToCertificates(privateKey, [legacy]));
        var merger = await ArchiveMerger.OpenAsync(legacyLayout, "Offline copies",
            (path, plain) => OfflineCacheLegacyCrypto.SealWithInfo(publicKey, path, plain, info),
            (path, bytes, _) => Task.FromResult(OfflineCacheLegacyCrypto.OpenWithCacheKey(privateKey, path, bytes)));
        await merger.MergeAsync(new ZipArchiveStorage(TestExports.Build(Doc,
            TestExports.Folder(Folder, null, "Contracts"), TestExports.Document(Doc, Folder, "Deal", Content))));
        merger.Flush();
        merger.Prune();

        var state = new CacheState { Cursor = "cursor-1" };
        await File.WriteAllBytesAsync(Path.Combine(_directory, "state.json"),
            OfflineCacheLegacyCrypto.SealWithInfo(publicKey, "state.json", JsonSerializer.SerializeToUtf8Bytes(state), info));
        var later = Guid.NewGuid();
        var ticks = DateTime.UtcNow.Ticks - TimeSpan.FromMinutes(5).Ticks;
        Directory.CreateDirectory(Path.Combine(_directory, "journal"));
        var journalItem = new KeptItem(
            Export: TestExports.Build(later, TestExports.Folder(Folder, null, "Contracts"), TestExports.Document(later, Folder, "Addendum", Content)),
            Anchor: later);
        await File.WriteAllBytesAsync(Path.Combine(_directory, "journal", $"{ticks:D19}-{later:N}"),
            OfflineCacheLegacyCrypto.SealWithInfo(publicKey, $"journal/{ticks:D19}-{later:N}", JsonSerializer.SerializeToUtf8Bytes(journalItem), info));

        var cache = Cache();
        Assert.True(cache.Exists);
        var archive = await cache.ArchiveAsync();
        Assert.Equal(1, _cardAsked);
        Assert.NotNull(archive.Document(Doc));
        Assert.NotNull(archive.Document(later));
        Assert.False(File.Exists(Path.Combine(_directory, "cache.key.p7m")));
        Assert.False(Directory.Exists(legacyLayout));
        Assert.True(File.Exists(Path.Combine(_directory, "store-key.p7m")));
        var migrated = await cache.WithKeyAsync(async () => (await cache.OpenSessionAsync()).State);
        Assert.Equal("cursor-1", migrated.Cursor);
    }

    // A software stand-in for the card: an RSA reader certificate whose private key is in memory, opening the CMS
    // envelopes the engine seals to it.
    private sealed class RsaKey : KeysEnvelopeKey
    {
        private readonly RSA _rsa = RSA.Create(2048);

        public RsaKey()
        {
            var request = new CertificateRequest("CN=offline-profile-cache-test", _rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, critical: false));
            using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            Certificate = X509CertificateLoader.LoadCertificate(issued.RawData);
        }

        public X509Certificate2 Certificate { get; }

        public void Unlock()
        {
        }

        public byte[] Agree(byte[] originatorPoint) => throw new NotSupportedException("an RSA key does not do ECDH.");

        public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) => _rsa.Decrypt(encryptedKey, padding);

        public void Dispose()
        {
            Certificate.Dispose();
            _rsa.Dispose();
        }
    }
}
