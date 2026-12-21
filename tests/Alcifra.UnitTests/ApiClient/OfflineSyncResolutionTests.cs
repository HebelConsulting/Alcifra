using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Offline write-back slice 5 (ADR 1230): journal rewrites, per-kind conflict resolutions, duplicate merge and the
// external three-way merge-tool runner — all in the shared ApiClient core.
public sealed class OfflineSyncResolutionTests
{
    private static readonly Guid FolderId = Guid.NewGuid();
    private static readonly Guid ProposedDocId = Guid.NewGuid();
    private static readonly Guid ProposedVersionId = Guid.NewGuid();
    private static readonly Guid CandidateId = Guid.NewGuid();
    private static readonly Guid CandidateVersionId = Guid.NewGuid();
    private static readonly Guid LocalMaskId = Guid.NewGuid();
    private static readonly Guid LocalMaskVersionId = Guid.NewGuid();
    private static readonly Guid LocalFieldA = Guid.NewGuid();
    private static readonly Guid LocalFieldB = Guid.NewGuid();
    private static readonly Guid CandidateFieldA = Guid.NewGuid();
    private static readonly Guid AnnotationId = Guid.NewGuid();
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid FieldId = Guid.NewGuid();

    private static byte[] Snapshot(string? masksJson = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            Put("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
                offline = true,
            }));
            Put("sync/source.json", JsonSerializer.Serialize(new
            {
                apiRoot = "https://api.test",
                tenantId = Guid.NewGuid(),
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
            }));
            Put("masks/masks.json", masksJson ?? "[]");
            Put("sync/journal.jsonl", string.Empty);
        }

        return buffer.ToArray();
    }

    private static string MasksJson() => JsonSerializer.Serialize(new[]
    {
        new
        {
            maskId = LocalMaskId,
            wellKnown = false,
            version = new { maskVersionId = LocalMaskVersionId, name = "Case", versionNumber = 1 },
            fields = new[]
            {
                new { fieldDefinitionId = LocalFieldA, name = "Case", dataType = 0 },
                new { fieldDefinitionId = LocalFieldB, name = "Other", dataType = 0 },
            },
        },
    });

    private static async Task<(OfflineWorkingStore Store, string Directory)> NewStoreAsync(string? masksJson = null)
    {
        var directory = Directory.CreateTempSubdirectory("slice5-").FullName;
        var store = await OfflineWorkingStore.CreateOrReuseAsync(
            new ZipArchiveStorage(Snapshot(masksJson)), directory, "Road copy");
        return (store, directory);
    }

    private static OfflineSyncConflict AnnotationConflict(string text = "server text") => new()
    {
        Kind = "annotation",
        EntityId = AnnotationId,
        AnnotationId = AnnotationId,
        MarkupKind = 0,
        PageIndex = 0,
        PositionX = 0.1,
        PositionY = 0.2,
        Text = text,
        Color = "#FFEB3B",
        Present = true,
    };

    [Fact]
    public async Task Journal_edit_discards_pending_entries_and_rebuilds_the_chain()
    {
        var (store, directory) = await NewStoreAsync();
        try
        {
            var first = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: ProposedDocId, ParentId: FolderId), null,
                new NewDocumentPayload("New doc"));
            var second = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: ProposedDocId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "x")),
                new TagPayload("x"), dependencies: [1]);
            var third = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                new SyncJournalTarget(DocumentId: ProposedDocId, ChatMessageId: Guid.NewGuid()),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new ChatMessagePayload("note"), dependencies: [2]);

            var withoutFirst = await store.DiscardEntriesAsync([first.IdempotencyKey], cascadeDependants: false);
            Assert.Equal([second.IdempotencyKey, third.IdempotencyKey], withoutFirst.Select(e => e.IdempotencyKey));
            Assert.Empty(withoutFirst[0].Dependencies);
            Assert.Equal([1L], withoutFirst[1].Dependencies);
            SyncJournal.Validate(withoutFirst);

            var replacement = await store.ReplaceEntryAsync(second.IdempotencyKey, Guid.NewGuid(),
                SyncOperationKind.TagAdded, second.Target,
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(true, "x")),
                new TagPayload("x"));
            var afterReplace = await store.ReadJournalAsync();
            Assert.Equal(2, afterReplace.Count);
            Assert.Equal(replacement.IdempotencyKey, afterReplace[0].IdempotencyKey);
            Assert.Equal(third.IdempotencyKey, afterReplace[1].IdempotencyKey);
            Assert.Equal(replacement.Hash, afterReplace[1].PreviousHash);
            Assert.Equal(2, afterReplace[1].Sequence);
            SyncJournal.Validate(afterReplace);

            var cascaded = await store.DiscardEntriesAsync([replacement.IdempotencyKey], cascadeDependants: true);
            Assert.Empty(cascaded); // the chat entry depends on the replacement's sequence, so it is discarded with it
            SyncJournal.Validate(cascaded);

            var kept = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: ProposedDocId, ParentId: FolderId), null,
                new NewDocumentPayload("Kept doc"));
            var added = await store.EditJournalAsync(additions:
            [
                SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                    new SyncJournalTarget(DocumentId: ProposedDocId, ChatMessageId: Guid.NewGuid()),
                    new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                    new ChatMessagePayload("appended"), dependencies: [kept.IdempotencyKey]),
            ]);
            Assert.Equal(2, added.Count);
            Assert.Equal([1L], added[1].Dependencies);
            Assert.Equal(kept.Hash, added[1].PreviousHash);
            SyncJournal.Validate(added);

            await Assert.ThrowsAsync<SyncChainException>(() => store.EditJournalAsync(additions:
            [
                SyncJournalEditEntry.Create(kept.IdempotencyKey, SyncOperationKind.TagAdded,
                    new SyncJournalTarget(DocumentId: ProposedDocId), new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "x")),
                    new TagPayload("x")),
            ]));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Resolver_rebases_index_field_annotation_and_version_conflicts()
    {
        var (store, directory) = await NewStoreAsync();
        try
        {
            var field = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: DocumentId, FieldDefinitionId: FieldId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.IndexField(["old"])),
                new IndexFieldPayload(["local"]));
            var annotation = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.AnnotationUpdated,
                new SyncJournalTarget(DocumentId: DocumentId, VersionId: CandidateVersionId, AnnotationId: AnnotationId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Annotation(0, 0, 0.1, 0.2, null, null, null, "base", "#FFEB3B", null)),
                new AnnotationPayload(0, 0, 0.1, 0.2, null, null, null, "local", "#FFEB3B"));
            var versionBytes = Encoding.UTF8.GetBytes("local version");
            var versionSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(versionBytes));
            await store.PutLocalBlobAsync(versionBytes);
            var version = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: DocumentId, VersionId: Guid.NewGuid()),
                new SyncJournalBase(VersionId: Guid.NewGuid(), Sha256: new string('a', 64)),
                new NewVersionPayload(versionSha, ".txt", Comment: "local"));

            var resolver = new OfflineSyncResolver(store);

            var fieldConflict = new OfflineSyncConflict { Kind = "indexField", Values = ["old"] };
            var rebasedField = await resolver.KeepLocalAsync(field.IdempotencyKey, fieldConflict);
            Assert.NotEqual(field.IdempotencyKey, rebasedField.IdempotencyKey);
            Assert.Equal(OfflineSyncFingerprint.IndexField(["old"]), rebasedField.Base!.ItemFingerprint);
            Assert.Equal(["local"], SyncJournal.PayloadOf<IndexFieldPayload>(rebasedField).Values);

            var editedField = await resolver.EditMergedIndexFieldAsync(rebasedField.IdempotencyKey, fieldConflict, ["merged"]);
            Assert.Equal(["merged"], SyncJournal.PayloadOf<IndexFieldPayload>(editedField).Values);
            Assert.Equal(OfflineSyncFingerprint.IndexField(["old"]), editedField.Base!.ItemFingerprint);

            var annotationConflict = AnnotationConflict();
            var rebasedAnnotation = await resolver.KeepLocalAsync(annotation.IdempotencyKey, annotationConflict);
            Assert.Equal(OfflineSyncFingerprint.Annotation(0, 0, 0.1, 0.2, null, null, null, "server text", "#FFEB3B", null),
                rebasedAnnotation.Base!.ItemFingerprint);
            Assert.Equal(SyncOperationKind.AnnotationUpdated, rebasedAnnotation.Operation);

            var keepBoth = await resolver.KeepBothAsync(rebasedAnnotation.IdempotencyKey, annotationConflict);
            Assert.Equal(SyncOperationKind.AnnotationAdded, keepBoth.Operation);
            Assert.Equal(OfflineSyncFingerprint.Absent, keepBoth.Base!.ItemFingerprint);
            Assert.Equal("local", SyncJournal.PayloadOf<AnnotationPayload>(keepBoth).Text);

            var versionConflict = new OfflineSyncConflict
            {
                Kind = "version",
                EntityId = DocumentId,
                VersionId = CandidateVersionId,
                Sha256 = new string('b', 64),
                Present = true,
            };
            var rebasedVersion = await resolver.KeepLocalAsync(version.IdempotencyKey, versionConflict);
            Assert.Equal(CandidateVersionId, rebasedVersion.Base!.VersionId);
            Assert.Equal(new string('b', 64), rebasedVersion.Base.Sha256);

            var mergedBytes = Encoding.UTF8.GetBytes("merged version");
            var merged = await resolver.MergeVersionAsync(rebasedVersion.IdempotencyKey, versionConflict, mergedBytes, comment: "merged");
            var mergedPayload = SyncJournal.PayloadOf<NewVersionPayload>(merged);
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(mergedBytes)), mergedPayload.Sha256);
            Assert.Equal("merged", mergedPayload.Comment);
            Assert.Equal(CandidateVersionId, merged.Base!.VersionId);
            Assert.Equal(mergedBytes, await store.ReadLocalBlobAsync(mergedPayload.Sha256));
            SyncJournal.Validate(await store.ReadJournalAsync());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Resolver_files_duplicate_anyway_and_retargets_new_items()
    {
        var (store, directory) = await NewStoreAsync();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("duplicate");
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var document = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: ProposedDocId, ParentId: FolderId, VersionId: ProposedVersionId), null,
                new NewDocumentPayload("Duplicate", Sha256: sha, FileExtension: ".txt"));
            var version = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: DocumentId, VersionId: Guid.NewGuid()),
                new SyncJournalBase(VersionId: CandidateVersionId, Sha256: new string('c', 64)),
                new NewVersionPayload(sha, ".txt"));
            var resolver = new OfflineSyncResolver(store);

            var duplicateConflict = new OfflineSyncConflict
            {
                Kind = "content",
                Duplicates = [new OfflineSyncDuplicateCandidate { Id = CandidateId, Name = "Existing" }],
            };
            var allowed = await resolver.FileDuplicateAsNewAsync(document.IdempotencyKey, duplicateConflict);
            Assert.True(SyncJournal.PayloadOf<NewDocumentPayload>(allowed).AllowDuplicate);
            Assert.Equal(ProposedDocId, allowed.Target.DocumentId);

            var allowedVersion = await resolver.FileDuplicateAsNewAsync(version.IdempotencyKey, duplicateConflict);
            Assert.True(SyncJournal.PayloadOf<NewVersionPayload>(allowedVersion).AllowDuplicate);

            var newFolder = Guid.NewGuid();
            var retargeted = await resolver.RetargetAsync(allowed.IdempotencyKey, newFolder);
            Assert.Equal(newFolder, retargeted.Target.ParentId);
            Assert.True(SyncJournal.PayloadOf<NewDocumentPayload>(retargeted).AllowDuplicate);

            var newTargetDoc = Guid.NewGuid();
            var targetBase = new SyncJournalBase(VersionId: Guid.NewGuid(), Sha256: new string('d', 64));
            var retargetedVersion = await resolver.RetargetVersionAsync(allowedVersion.IdempotencyKey, newTargetDoc, targetBase);
            Assert.Equal(newTargetDoc, retargetedVersion.Target.DocumentId);
            Assert.Equal(targetBase, retargetedVersion.Base);

            var asNewDocument = await resolver.RetargetVersionAsNewDocumentAsync(retargetedVersion.IdempotencyKey, newFolder, "Filed elsewhere");
            Assert.Equal(SyncOperationKind.NewDocument, asNewDocument.Operation);
            Assert.Equal(newFolder, asNewDocument.Target.ParentId);
            Assert.Equal(retargetedVersion.Target.VersionId, asNewDocument.Target.VersionId);
            Assert.NotEqual(retargetedVersion.Target.DocumentId, asNewDocument.Target.DocumentId);
            var carried = SyncJournal.PayloadOf<NewDocumentPayload>(asNewDocument);
            Assert.Equal("Filed elsewhere", carried.Name);
            Assert.Equal(sha, carried.Sha256);
            SyncJournal.Validate(await store.ReadJournalAsync());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Duplicate_merge_translates_selected_items_and_reports_disabled_ones()
    {
        var (store, directory) = await NewStoreAsync(MasksJson());
        try
        {
            var resolver = new OfflineSyncResolver(store);
            var bytes = Encoding.UTF8.GetBytes("duplicate content");
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var source = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: ProposedDocId, ParentId: FolderId, VersionId: ProposedVersionId), null,
                new NewDocumentPayload("Local duplicate", MaskVersionId: LocalMaskVersionId, Sha256: sha, FileExtension: ".txt"));
            var tag = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: ProposedDocId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "urgent")),
                new TagPayload("Urgent"), dependencies: [1]);
            var field = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: ProposedDocId, FieldDefinitionId: LocalFieldA),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.IndexField([])),
                new IndexFieldPayload(["369"]), dependencies: [1]);
            var unmappedField = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: ProposedDocId, FieldDefinitionId: LocalFieldB),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.IndexField([])),
                new IndexFieldPayload(["x"]), dependencies: [1]);
            var annotation = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
                new SyncJournalTarget(DocumentId: ProposedDocId, VersionId: ProposedVersionId, AnnotationId: AnnotationId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new AnnotationPayload(0, 0, 0.2, 0.3, null, null, null, "Note", "#FFEB3B"), dependencies: [1]);
            var rename = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.Rename,
                new SyncJournalTarget(DocumentId: ProposedDocId), new SyncJournalBase(DocumentEtag: "\"e\""),
                new RenamePayload("Renamed"), dependencies: [1]);
            var chat = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                new SyncJournalTarget(DocumentId: ProposedDocId, ChatMessageId: Guid.NewGuid()),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new ChatMessagePayload("unselected note"), dependencies: [1]);

            var candidate = new OfflineDuplicateCandidateState(
                CandidateId, "Existing doc", $"/api/documents/{CandidateId}", LocalMaskId, LocalMaskVersionId,
                CandidateVersionId, new string('e', 64),
                new Dictionary<Guid, IReadOnlyList<string>> { [CandidateFieldA] = ["old case"] },
                new Dictionary<string, IReadOnlyList<string>> { ["Case"] = ["old case"] },
                new Dictionary<string, Guid> { ["Case"] = CandidateFieldA },
                new HashSet<string> { "existing" });
            var conflict = new OfflineSyncConflict
            {
                Kind = "content",
                Duplicates = [new OfflineSyncDuplicateCandidate { Id = CandidateId, Name = "Existing doc" }],
            };

            var plan = await OfflineDuplicateMerge.ApplyAsync(
                store,
                await OfflineSyncBaseState.OpenAsync(store.Base),
                source.IdempotencyKey,
                conflict,
                candidate,
                [tag.IdempotencyKey, field.IdempotencyKey, unmappedField.IdempotencyKey, annotation.IdempotencyKey, rename.IdempotencyKey]);

            Assert.Equal([source.IdempotencyKey], plan.DiscardedKeys);
            Assert.Contains(plan.Disabled, d => d.EntryIdempotencyKey == unmappedField.IdempotencyKey
                && d.Reason.Contains("no field named 'Other'", StringComparison.Ordinal));
            Assert.Contains(plan.Disabled, d => d.EntryIdempotencyKey == rename.IdempotencyKey
                && d.Reason.Contains("keeps its name", StringComparison.Ordinal));
            Assert.DoesNotContain(plan.Journal, e => e.IdempotencyKey == source.IdempotencyKey);

            var mergedTag = plan.MergedEntries.Single(e => e.Operation == SyncOperationKind.TagAdded);
            Assert.Equal(CandidateId, mergedTag.Target.DocumentId);
            Assert.Equal(OfflineSyncFingerprint.Tag(false, "urgent"), mergedTag.Base!.ItemFingerprint);

            var mergedField = plan.MergedEntries.Single(e => e.Operation == SyncOperationKind.IndexFieldSet);
            Assert.Equal(CandidateId, mergedField.Target.DocumentId);
            Assert.Equal(CandidateFieldA, mergedField.Target.FieldDefinitionId);
            Assert.Equal(OfflineSyncFingerprint.IndexField(["old case"]), mergedField.Base!.ItemFingerprint);

            var mergedAnnotation = plan.MergedEntries.Single(e => e.Operation == SyncOperationKind.AnnotationAdded);
            Assert.Equal(CandidateId, mergedAnnotation.Target.DocumentId);
            Assert.Equal(CandidateVersionId, mergedAnnotation.Target.VersionId);
            Assert.Equal(OfflineSyncFingerprint.Absent, mergedAnnotation.Base!.ItemFingerprint);

            var retargetedChat = plan.Journal.Single(e => e.Operation == SyncOperationKind.ChatMessageAdded);
            Assert.Equal(CandidateId, retargetedChat.Target.DocumentId);
            Assert.NotEqual(chat.IdempotencyKey, retargetedChat.IdempotencyKey);
            SyncJournal.Validate(plan.Journal);

            // Keep-server discards the remaining pending entries and their dependants.
            var discardSource = plan.Journal.Single(e => e.IdempotencyKey == mergedTag.IdempotencyKey);
            var afterDiscard = await resolver.KeepServerAsync(discardSource.IdempotencyKey);
            SyncJournal.Validate(afterDiscard);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Merge_tool_substitutes_paths_and_reports_failure_missing_result_and_bad_command()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var local = Encoding.UTF8.GetBytes("LOCAL");
        var server = Encoding.UTF8.GetBytes("SERVER");
        var baseBytes = Encoding.UTF8.GetBytes("BASE");
        var command = new OfflineMergeToolCommand(
            "/bin/sh -c 'cat \"$1\" \"$2\" > \"$3\"' merge {local} {server} {result}", TimeSpan.FromSeconds(10));

        var merged = await OfflineMergeTool.RunAsync(command, baseBytes, local, server, ".txt");
        Assert.True(merged.Succeeded, merged.Error);
        Assert.Equal("LOCALSERVER", Encoding.UTF8.GetString(merged.Content!));

        var failing = await OfflineMergeTool.RunAsync(
            new OfflineMergeToolCommand("/bin/sh -c 'exit 7'"), baseBytes, local, server, ".txt");
        Assert.False(failing.Succeeded);
        Assert.Equal(7, failing.ExitCode);

        var missing = await OfflineMergeTool.RunAsync(
            new OfflineMergeToolCommand("/bin/sh -c 'exit 0'"), baseBytes, local, server, ".txt");
        Assert.False(missing.Succeeded);
        Assert.Contains("no result file", missing.Error, StringComparison.Ordinal);

        await Assert.ThrowsAsync<OfflineMergeToolException>(() =>
            OfflineMergeTool.RunAsync(new OfflineMergeToolCommand("merge 'unterminated"), baseBytes, local, server, ".txt"));

        var timedOut = await OfflineMergeTool.RunAsync(
            new OfflineMergeToolCommand("/bin/sh -c 'sleep 5'", TimeSpan.FromMilliseconds(50)), baseBytes, local, server, ".txt");
        Assert.False(timedOut.Succeeded);
        Assert.Contains("did not finish", timedOut.Error, StringComparison.Ordinal);
    }
}
