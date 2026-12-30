using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Offline write-back desktop UI foundation: the shared edit session records every v1 edit in the overlay journal
// against the base snapshot, enforces the snapshot's capabilities, coalesces repeated edits, and the overlay
// snapshot shows the result to the offline responder without touching the base.
public sealed class OfflineEditSessionTests
{
    private static readonly Guid RootId = Guid.NewGuid();
    private static readonly Guid FolderId = Guid.NewGuid();
    private static readonly Guid DocId = Guid.NewGuid();
    private static readonly Guid TargetDocId = Guid.NewGuid();
    private static readonly Guid ReadOnlyDocId = Guid.NewGuid();
    private static readonly Guid ConvertedDocId = Guid.NewGuid();
    private static readonly Guid VersionId = Guid.NewGuid();
    private static readonly Guid TargetVersionId = Guid.NewGuid();
    private static readonly Guid ReadOnlyVersionId = Guid.NewGuid();
    private static readonly Guid ConvertedVersionId = Guid.NewGuid();
    private static readonly Guid ConvertedAnnotationId = Guid.NewGuid();
    private static readonly Guid MaskId = Guid.NewGuid();
    private static readonly Guid MaskVersionId = Guid.NewGuid();
    private static readonly Guid FieldId = Guid.NewGuid();
    private static readonly Guid AnnotationId = Guid.NewGuid();
    private static readonly Guid MessageId = Guid.NewGuid();
    private static readonly Guid ReferenceId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] Snapshot()
    {
        var baseContent = Encoding.UTF8.GetBytes("base content");
        var targetContent = Encoding.UTF8.GetBytes("target content");
        var readOnlyContent = Encoding.UTF8.GetBytes("read only");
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
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
                root = new { documentId = RootId, name = "Repo" },
                offline = true,
            }));
            Put("sync/source.json", JsonSerializer.Serialize(new
            {
                apiRoot = "https://api.test",
                tenantId = Guid.NewGuid(),
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
            }));
            Put("principals/principals.json", JsonSerializer.Serialize(new
            {
                users = new[] { new { id = UserId, displayName = "Me" } },
                serviceAccounts = Array.Empty<object>(),
                groups = Array.Empty<object>(),
            }));
            Put("masks/masks.json", JsonSerializer.Serialize(new[]
            {
                new
                {
                    maskId = MaskId,
                    wellKnown = false,
                    version = new { maskVersionId = MaskVersionId, name = "Case", versionNumber = 1 },
                    fields = new[] { new { fieldDefinitionId = FieldId, name = "Case number", dataType = 0 } },
                },
            }));
            Put("tree/documents.jsonl", Lines(
                new { id = RootId, name = "Repo", createdAt = "2026-01-01T00:00:00Z" },
                new { id = FolderId, parentId = RootId, name = "Folder", createdAt = "2026-01-01T00:00:00Z" },
                new { id = DocId, parentId = FolderId, name = "Document", maskVersionId = MaskVersionId, versionCount = 1, createdAt = "2026-01-01T00:00:00Z" },
                new { id = TargetDocId, parentId = FolderId, name = "Target", versionCount = 1, createdAt = "2026-01-01T00:00:00Z" },
                new { id = ReadOnlyDocId, parentId = FolderId, name = "Read only", versionCount = 1, createdAt = "2026-01-01T00:00:00Z" },
                new { id = ConvertedDocId, parentId = FolderId, name = "Converted", versionCount = 1, createdAt = "2026-01-01T00:00:00Z" }));
            Put("tree/versions.jsonl", Lines(
                // PDF originals: annotations apply only where they land on the document's own pages (ADR 1268).
                new { id = VersionId, documentId = DocId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = Sha(baseContent), blobRef = Sha(baseContent), fileExtension = ".pdf" },
                new { id = TargetVersionId, documentId = TargetDocId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = Sha(targetContent), blobRef = Sha(targetContent), fileExtension = ".pdf" },
                new { id = ReadOnlyVersionId, documentId = ReadOnlyDocId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = Sha(readOnlyContent), blobRef = Sha(readOnlyContent), fileExtension = ".pdf" },
                // A converted preview's pages are a rendition, not the document's own (ADR 1268).
                new { id = ConvertedVersionId, documentId = ConvertedDocId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = Sha(readOnlyContent), blobRef = Sha(readOnlyContent), fileExtension = ".docx" }));
            Put("tree/index-data.jsonl", Lines(
                new { documentId = DocId, fieldDefinitionId = FieldId, value = "A", ordinal = 0 }));
            Put("tree/document-tags.jsonl", Lines(
                new { documentId = DocId, tag = "base-tag" }));
            Put("tree/annotations.jsonl", Lines(
                new
                {
                    id = AnnotationId,
                    documentId = DocId,
                    documentVersionId = VersionId,
                    pageIndex = 0,
                    kind = 0,
                    positionX = 0.1,
                    positionY = 0.2,
                    text = "Base note",
                    color = "#FFEB3B",
                    createdAt = "2026-01-01T00:00:00Z",
                },
                new
                {
                    id = ConvertedAnnotationId,
                    documentId = ConvertedDocId,
                    documentVersionId = ConvertedVersionId,
                    pageIndex = 0,
                    kind = 0,
                    positionX = 0.1,
                    positionY = 0.2,
                    text = "Converted note",
                    color = "#FFEB3B",
                    createdAt = "2026-01-01T00:00:00Z",
                }));
            Put("tree/chat.jsonl", Lines(
                new { id = MessageId, documentId = DocId, body = "Base message", createdAt = "2026-01-01T00:00:00Z" }));
            Put("tree/references.jsonl", Lines(
                new { id = ReferenceId, parentFolderId = FolderId, targetDocumentId = TargetDocId, createdAt = "2026-01-01T00:00:00Z" }));
            Put("sync/tags.jsonl", Lines(
                new { documentId = RootId, etag = "\"root\"", versions = Array.Empty<object>() },
                new { documentId = FolderId, etag = "\"folder\"", versions = Array.Empty<object>() },
                new { documentId = DocId, etag = "\"doc\"", currentVersionId = VersionId, versions = new[] { new { id = VersionId, versionNumber = 1, sha256 = Sha(baseContent) } } },
                new { documentId = TargetDocId, etag = "\"target\"", currentVersionId = TargetVersionId, versions = new[] { new { id = TargetVersionId, versionNumber = 1, sha256 = Sha(targetContent) } } },
                new { documentId = ReadOnlyDocId, etag = "\"readonly\"", currentVersionId = ReadOnlyVersionId, versions = new[] { new { id = ReadOnlyVersionId, versionNumber = 1, sha256 = Sha(readOnlyContent) } } },
                new { documentId = ConvertedDocId, etag = "\"converted\"", currentVersionId = ConvertedVersionId, versions = new[] { new { id = ConvertedVersionId, versionNumber = 1, sha256 = Sha(readOnlyContent) } } }));
            Put("sync/capabilities.jsonl", Lines(
                new { documentId = RootId, canSee = true, canCreateSubItems = true, canEditIndexData = true, canAnnotate = true, canEditContent = true, canDelete = true, canMove = true },
                new { documentId = FolderId, canSee = true, canCreateSubItems = true, canEditIndexData = true, canAnnotate = true },
                new { documentId = DocId, canSee = true, canReadContent = true, canEditContent = true, canEditIndexData = true, canAnnotate = true, canDelete = true, canMove = true, canCreateSubItems = true },
                new { documentId = TargetDocId, canSee = true },
                new { documentId = ReadOnlyDocId, canSee = true, canReadContent = true, canEditContent = false, canEditIndexData = false, canAnnotate = false, canDelete = false, canMove = false },
                new { documentId = ConvertedDocId, canSee = true, canReadContent = true, canEditContent = true, canAnnotate = true, canDelete = true, canMove = false }));
            Put("sync/journal.jsonl", string.Empty);
            PutBytes($"blobs/{Sha(baseContent)}", baseContent);
            PutBytes($"blobs/{Sha(targetContent)}", targetContent);
            PutBytes($"blobs/{Sha(readOnlyContent)}", readOnlyContent);
        }

        return buffer.ToArray();
    }

    private static string Lines(params object[] rows) =>
        string.Concat(rows.Select(r => JsonSerializer.Serialize(r) + "\n"));

    private static async Task<(OfflineWorkingStore Store, OfflineEditSession Session, string Directory)> OpenAsync()
    {
        var directory = Directory.CreateTempSubdirectory("edit-session-").FullName;
        var store = await OfflineWorkingStore.CreateOrReuseAsync(
            new ZipArchiveStorage(Snapshot()), directory, "Road copy");
        var session = await OfflineEditSession.OpenAsync(store, new OfflineSnapshotAuthor(UserId, "Me"));
        return (store, session, directory);
    }

    [Fact]
    public async Task New_items_and_existing_edits_appear_in_the_overlay_without_touching_the_base()
    {
        var (store, session, directory) = await OpenAsync();
        try
        {
            var folderOutcome = await session.CreateFolderAsync(RootId, "New folder");
            var newFolderId = folderOutcome.Changed.Single().Target.DocumentId!.Value;
            var docOutcome = await session.CreateDocumentAsync(newFolderId, "New doc.pdf",
                Encoding.UTF8.GetBytes("hello offline"), ".pdf", MaskVersionId);
            var newDocId = docOutcome.Changed.Single().Target.DocumentId!.Value;
            var newVersionId = docOutcome.Changed.Single().Target.VersionId!.Value;
            await session.SetIndexFieldAsync(newDocId, FieldId, ["N-1"]);
            await session.AddAnnotationAsync(newDocId, newVersionId,
                new AnnotationPayload(0, 0, 0.3, 0.4, 0.2, 0.1, null, "New note", "#FFEB3B"));
            await session.AddChatMessageAsync(newDocId, "Hello chat");
            await session.AddReferenceAsync(FolderId, newDocId);

            var versionOutcome = await session.CreateVersionAsync(DocId, Encoding.UTF8.GetBytes("second version"), ".pdf", "offline v2");
            var proposedVersion = versionOutcome.Changed.Single().Target.VersionId!.Value;
            await session.SetIndexFieldAsync(DocId, FieldId, ["B"]);
            await session.SetTagsAsync(DocId, ["base-tag", "new-tag"]);
            await session.RenameAsync(DocId, "Renamed");
            await session.MoveAsync(DocId, RootId);

            var snapshot = await session.SnapshotAsync();
            var archive = await OfflineArchive.OpenAsync(snapshot);
            Assert.NotNull(archive.Document(newFolderId));
            Assert.Equal(RootId, archive.Document(newFolderId)!.ParentId);
            var created = archive.Document(newDocId);
            Assert.NotNull(created);
            Assert.Equal("New doc.pdf", created!.Name);
            var createdVersion = Assert.Single(archive.Versions(newDocId));
            Assert.Equal(newVersionId, createdVersion.Id);
            Assert.Equal("hello offline", Encoding.UTF8.GetString((await snapshot.ReadAsync($"blobs/{createdVersion.Sha256}"))!));
            Assert.Equal(["N-1"], archive.Fields(newDocId).Single(f => f.Name == "Case number").Values);
            Assert.Equal("New note", Assert.Single(archive.Annotations(newVersionId)).Text);
            Assert.Equal("Hello chat", Assert.Single(archive.Chat(newDocId)).Body);
            Assert.Equal("Renamed", archive.Document(DocId)!.Name);
            Assert.Equal(RootId, archive.Document(DocId)!.ParentId);
            var versions = archive.Versions(DocId);
            Assert.Equal(2, versions.Count);
            Assert.Equal(proposedVersion, versions[0].Id);
            Assert.Equal(["B"], archive.Fields(DocId).Single().Values);
            Assert.Contains("new-tag", await ReadTagsAsync(snapshot, DocId));
            Assert.Contains(newDocId, archive.References(FolderId).Select(r => r.TargetId));

            // The base snapshot and archive file are untouched.
            Assert.DoesNotContain("New doc", Encoding.UTF8.GetString((await store.Base.ReadAsync("tree/documents.jsonl"))!));
            Assert.Equal("\"doc\"", (await OfflineSyncBaseState.OpenAsync(store.Base)).DocumentEtag(DocId));
            Assert.True(File.Exists(Path.Combine(directory, "store.json")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_new_note_is_journaled_as_a_note_document_with_its_rfc822_content()
    {
        var (store, session, directory) = await OpenAsync();
        try
        {
            var outcome = await session.CreateNoteAsync(FolderId, "Shopping", "milk and eggs");
            var entry = outcome.Changed.Single();
            Assert.Equal(SyncOperationKind.NewDocument, entry.Operation);
            var payload = SyncJournal.PayloadOf<NewDocumentPayload>(entry);
            Assert.True(payload.Note);
            Assert.Equal(".eml", payload.FileExtension);
            Assert.False(string.IsNullOrEmpty(payload.NoteUuid));

            var snapshot = await session.SnapshotAsync();
            var archive = await OfflineArchive.OpenAsync(snapshot);
            var id = entry.Target.DocumentId!.Value;
            Assert.Equal("Shopping", archive.Document(id)!.Name);
            var version = Assert.Single(archive.Versions(id));
            var bytes = await snapshot.ReadAsync($"blobs/{version.Sha256}");
            Assert.NotNull(bytes);
            var text = Encoding.UTF8.GetString(bytes);
            Assert.Contains("milk and eggs", text);
            Assert.Contains(payload.NoteUuid!, text);

            var second = await session.CreateNoteAsync(FolderId, "Shopping", "another");
            Assert.Equal("Shopping (2)", SyncJournal.PayloadOf<NewDocumentPayload>(second.Changed.Single()).Name);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Typed_folders_and_typed_cards_keep_their_fields_and_structured_payload()
    {
        var (store, session, directory) = await OpenAsync();
        try
        {
            var folderOutcome = await session.CreateFolderAsync(RootId, "Case folder", MaskVersionId,
                [new OfflineFieldValue(FieldId, ["N-1"])]);
            var folderEntry = Assert.Single(folderOutcome.Changed);
            var folderPayload = SyncJournal.PayloadOf<NewFolderPayload>(folderEntry);
            Assert.Equal(MaskVersionId, folderPayload.MaskVersionId);
            Assert.Equal(["N-1"], folderPayload.Fields!.Single().Values);
            var folderId = folderEntry.Target.DocumentId!.Value;

            const string card = """{"givenName":"Ada","familyName":"Lovelace"}""";
            var cardOutcome = await session.CreateTypedCardAsync(folderId, "contact", "Ada Lovelace", card);
            var cardEntry = Assert.Single(cardOutcome.Changed);
            var cardPayload = SyncJournal.PayloadOf<NewDocumentPayload>(cardEntry);
            Assert.Equal("contact", cardPayload.TypedCardKind);
            Assert.Equal(card, cardPayload.TypedCardJson);
            Assert.Equal(SyncOperationKind.NewDocument, cardEntry.Operation);

            await Assert.ThrowsAsync<OfflineEditException>(() =>
                session.CreateTypedCardAsync(folderId, "folder", "Not a card", card));

            var snapshot = await session.SnapshotAsync();
            var archive = await OfflineArchive.OpenAsync(snapshot);
            Assert.Equal(["N-1"], archive.Fields(folderId).Single(f => f.Name == "Case number").Values);
            Assert.Equal("Ada Lovelace", archive.Document(cardEntry.Target.DocumentId!.Value)!.Name);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Capabilities_refuse_and_repeated_edits_coalesce_to_the_latest_value()
    {
        var (store, session, directory) = await OpenAsync();
        try
        {
            await Assert.ThrowsAsync<OfflineEditException>(() => session.SetIndexFieldAsync(ReadOnlyDocId, FieldId, ["X"]));
            await Assert.ThrowsAsync<OfflineEditException>(() => session.RenameAsync(ReadOnlyDocId, "No"));
            await Assert.ThrowsAsync<OfflineEditException>(() => session.CreateFolderAsync(ReadOnlyDocId, "No"));

            await session.SetIndexFieldAsync(DocId, FieldId, ["B"]);
            await session.SetIndexFieldAsync(DocId, FieldId, ["C"]);
            await session.RenameAsync(DocId, "First");
            await session.RenameAsync(DocId, "Second");
            var annotation = (await session.AddAnnotationAsync(DocId, VersionId,
                new AnnotationPayload(0, 0, 0.1, 0.1, 0.2, 0.1, null, "first", "#FFEB3B"))).Changed.Single().Target.AnnotationId!.Value;
            await session.UpdateAnnotationAsync(DocId, VersionId, annotation,
                new AnnotationPayload(0, 0, 0.5, 0.5, 0.2, 0.1, null, "second", "#FFEB3B"));

            var journal = await store.ReadJournalAsync();
            Assert.Single(journal, e => e.Operation == SyncOperationKind.IndexFieldSet);
            Assert.Equal(["C"], SyncJournal.PayloadOf<IndexFieldPayload>(journal.Single(e => e.Operation == SyncOperationKind.IndexFieldSet)).Values);
            Assert.Single(journal, e => e.Operation == SyncOperationKind.Rename);
            Assert.Equal("Second", SyncJournal.PayloadOf<RenamePayload>(journal.Single(e => e.Operation == SyncOperationKind.Rename)).Name);
            Assert.Single(journal, e => e.Operation == SyncOperationKind.AnnotationAdded && e.Target.AnnotationId == annotation);
            Assert.DoesNotContain(journal, e => e.Operation == SyncOperationKind.AnnotationUpdated);
            Assert.Equal("second", SyncJournal.PayloadOf<AnnotationPayload>(journal.Single(e => e.Target.AnnotationId == annotation)).Text);

            await session.AddChatMessageAsync(DocId, "Hi");
            var afterChat = await store.ReadJournalAsync();
            var chatKey = afterChat.Single(e => e.Operation == SyncOperationKind.ChatMessageAdded).IdempotencyKey;
            await session.RemoveReferenceAsync(FolderId, ReferenceId);
            Assert.Contains(await store.ReadJournalAsync(), e => e.Operation == SyncOperationKind.ReferenceRemoved);
            Assert.NotEqual(Guid.Empty, chatKey);

            // Removing a tag added locally cancels the pending add entirely.
            var localFolder = (await session.CreateFolderAsync(RootId, "Temp")).Changed.Single().Target.DocumentId!.Value;
            await session.SetTagsAsync(localFolder, ["one"]);
            await session.SetTagsAsync(localFolder, []);
            Assert.DoesNotContain(await store.ReadJournalAsync(), e => e.Target.DocumentId == localFolder && e.Operation is SyncOperationKind.TagAdded or SyncOperationKind.TagRemoved);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_locally_created_items_discards_their_entries_and_existing_delete_rebaselines()
    {
        var (store, session, directory) = await OpenAsync();
        try
        {
            var docOutcome = await session.CreateDocumentAsync(FolderId, "Temporary", Encoding.UTF8.GetBytes("temp"), ".txt");
            var tempDoc = docOutcome.Changed.Single().Target.DocumentId!.Value;
            await session.SetIndexFieldAsync(tempDoc, FieldId, ["x"]);
            await session.AddChatMessageAsync(tempDoc, "note");
            await session.DeleteAsync(tempDoc);
            Assert.DoesNotContain(await store.ReadJournalAsync(), e => e.Target.DocumentId == tempDoc || e.Target.ParentId == tempDoc);

            await session.SetIndexFieldAsync(DocId, FieldId, ["B"]);
            await session.SetTagsAsync(DocId, ["changed"]);
            await session.DeleteAsync(DocId);
            var journal = await store.ReadJournalAsync();
            var delete = Assert.Single(journal);
            Assert.Equal(SyncOperationKind.Delete, delete.Operation);
            Assert.Equal("\"doc\"", delete.Base!.DocumentEtag);

            await session.SaveDetailAsync(DocId, "Ignored", [], []);
            await Assert.ThrowsAsync<OfflineEditException>(() => session.RenameAsync(ReadOnlyDocId, "No"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Auto_sync_offers_clean_batches_once_and_skips_blocked_or_answered_ones()
    {
        var (store, session, directory) = await OpenAsync();
        try
        {
            await session.SetIndexFieldAsync(DocId, FieldId, ["B"]);
            await session.RenameAsync(DocId, "Renamed");
            var first = await OfflineAutoSync.FindAsync(store);
            Assert.NotNull(first);
            Assert.Equal(2, first!.Count);
            Assert.Equal(first.BatchKey, (await OfflineAutoSync.FindAsync(store))!.BatchKey);

            await OfflineAutoSync.MarkHandledAsync(store, first.BatchKey);
            Assert.Null(await OfflineAutoSync.FindAsync(store));

            await session.AddChatMessageAsync(DocId, "New batch");
            var second = await OfflineAutoSync.FindAsync(store);
            Assert.NotNull(second);
            Assert.Equal(3, second!.Count);
            Assert.NotEqual(first.BatchKey, second.BatchKey);

            // A conflict on one entry blocks only itself (nothing here depends on it).
            var state = await OfflineSyncState.LoadAsync(store);
            var fieldEntry = (await store.ReadJournalAsync()).Single(e => e.Operation == SyncOperationKind.IndexFieldSet);
            state.Entries[fieldEntry.IdempotencyKey] = new OfflineEntryResult("conflicted", "OFFLINE_SYNC_CONFLICT", null, null, DateTimeOffset.UtcNow);
            await state.SaveAsync(store);
            await OfflineAutoSync.MarkHandledAsync(store, second.BatchKey);
            var reduced = await OfflineAutoSync.FindAsync(store);
            Assert.NotNull(reduced);
            Assert.Equal(2, reduced!.Count);
            Assert.DoesNotContain(fieldEntry.IdempotencyKey, reduced.EntryKeys);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Editing_a_chat_message_records_the_base_fingerprint_and_coalesces_a_pending_add()
    {
        var (store, session, directory) = await OpenAsync();
        try
        {
            await session.EditChatMessageAsync(DocId, MessageId, "Edited");
            var edit = Assert.Single(await store.ReadJournalAsync());
            Assert.Equal(SyncOperationKind.ChatMessageEdited, edit.Operation);
            Assert.Equal(OfflineSyncFingerprint.ChatMessage("Base message", null), edit.Base!.ItemFingerprint);

            await session.EditChatMessageAsync(DocId, MessageId, "Edited again");
            edit = Assert.Single(await store.ReadJournalAsync());
            Assert.Equal("Edited again", SyncJournal.PayloadOf<ChatMessagePayload>(edit).Body);

            var added = await session.AddChatMessageAsync(DocId, "Local message");
            var localId = added.Changed.Single().Target.ChatMessageId!.Value;
            await session.EditChatMessageAsync(DocId, localId, "Local message edited");

            var journal = await store.ReadJournalAsync();
            Assert.DoesNotContain(journal, e => e.Operation == SyncOperationKind.ChatMessageEdited && e.Target.ChatMessageId == localId);
            var addedEntry = journal.Single(e => e.Operation == SyncOperationKind.ChatMessageAdded && e.Target.ChatMessageId == localId);
            Assert.Equal("Local message edited", SyncJournal.PayloadOf<ChatMessagePayload>(addedEntry).Body);

            var archive = await OfflineArchive.OpenAsync(await session.SnapshotAsync());
            var edited = Assert.Single(archive.Chat(DocId), m => m.Id == MessageId);
            Assert.Equal("Edited again", edited.Body);
            Assert.NotNull(edited.EditedAt);
            var localEdited = Assert.Single(archive.Chat(DocId), m => m.Id == localId);
            Assert.Equal("Local message edited", localEdited.Body);
            Assert.NotNull(localEdited.EditedAt);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Converted_previews_refuse_annotation_writes_and_keep_existing_marks_deletable()
    {
        // ADR 1268: annotations apply only to PDF and image originals. A converted preview's existing mark stays
        // listed and deletable, but no mark can be added or edited — offline the same rule holds, so the journal
        // never carries a write the server would refuse at sync.
        var (store, session, directory) = await OpenAsync();
        try
        {
            await Assert.ThrowsAsync<OfflineEditException>(() => session.AddAnnotationAsync(ConvertedDocId, ConvertedVersionId,
                new AnnotationPayload(0, 0, 0.2, 0.2, 0.2, 0.1, null, "New", "#FFEB3B")));
            await Assert.ThrowsAsync<OfflineEditException>(() => session.UpdateAnnotationAsync(ConvertedDocId, ConvertedVersionId, ConvertedAnnotationId,
                new AnnotationPayload(0, 0, 0.3, 0.3, 0.2, 0.1, null, "Edited", "#FFEB3B")));
            Assert.Empty(await store.ReadJournalAsync());

            await session.DeleteAnnotationAsync(ConvertedDocId, ConvertedVersionId, ConvertedAnnotationId);
            Assert.Contains(await store.ReadJournalAsync(),
                e => e.Operation == SyncOperationKind.AnnotationDeleted && e.Target.AnnotationId == ConvertedAnnotationId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<List<string>> ReadTagsAsync(OfflineWorkingSnapshot snapshot, Guid documentId)
    {
        var text = Encoding.UTF8.GetString((await snapshot.ReadAsync("tree/document-tags.jsonl"))!);
        var tags = new List<string>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var row = JsonDocument.Parse(line);
            if (row.RootElement.GetProperty("documentId").GetGuid() == documentId)
            {
                tags.Add(row.RootElement.GetProperty("tag").GetString()!);
            }
        }

        return tags;
    }
}
