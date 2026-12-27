using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.TestModule;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Infrastructure.OfflineSync;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// Offline write-back batches (ADR 1230 slice 3): a signed batch stages/apply existing-document changes item-wise
// through the server spine and the shared client, conflicts per item, applies clean items, carries id mappings,
// records structured offline-origin audit, and keeps completed items idempotent.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task A_signed_batch_applies_existing_document_changes_through_the_shared_client()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, deviceId) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));

            // A Case document with one indexed field (the test module's Case mask).
            var caseNumberField = await FieldIdAsync(rig.TenantId, TestModule.TestModule.CaseMaskId, "Case number");
            var registerId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Register {Guid.NewGuid():N}", maskId = TestModule.TestModule.RegisterMaskId })).GetProperty("id").GetGuid();
            var caseId = (await TestJson.Post(rig.Admin, $"/api/documents/{registerId}/children", new
            {
                name = "Case folder",
                maskId = TestModule.TestModule.CaseMaskId,
                fields = new[] { new { fieldDefinitionId = caseNumberField, values = new[] { "C-1" } } },
            })).GetProperty("id").GetGuid();

            // A document with a version (annotations), plus a reference target, plus a document to delete.
            var docId = await CreateDocumentAsync(rig, "Offline document", "content");
            var versionId = await CurrentVersionAsync(rig, docId);
            var targetId = await CreateDocumentAsync(rig, "Reference target", "target");
            var toDeleteId = await CreateDocumentAsync(rig, "Delete offline", "bye");
            var deleteEtag = await DocumentEtagAsync(rig, toDeleteId);
            var annotationId = Guid.CreateVersion7();
            var chatId = Guid.CreateVersion7();
            var referenceId = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;

            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: caseId, FieldDefinitionId: caseNumberField),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.IndexField(["C-1"])),
                new IndexFieldPayload(["C-2"]), authoredAt: now));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: docId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "urgent")),
                new TagPayload("Urgent"), authoredAt: now.AddSeconds(1)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
                new SyncJournalTarget(DocumentId: docId, VersionId: versionId, AnnotationId: annotationId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new AnnotationPayload(0, 0, 0.25, 0.4, null, null, null, "Offline note", "#FFEB3B"), authoredAt: now.AddSeconds(2)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                new SyncJournalTarget(DocumentId: docId, ChatMessageId: chatId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new ChatMessagePayload("Hello offline"), authoredAt: now.AddSeconds(3)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.ReferenceAdded,
                new SyncJournalTarget(ParentId: rig.RepoId, ReferenceId: referenceId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new ReferencePayload(targetId), authoredAt: now.AddSeconds(4)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.Delete,
                new SyncJournalTarget(DocumentId: toDeleteId),
                new SyncJournalBase(DocumentEtag: deleteEtag),
                new SyncEmptyPayload(), authoredAt: now.AddSeconds(5)));

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var (state, created) = await sync.CreateOrResumeAsync(batch);
            Assert.True(created);
            Assert.Equal("active", state.Status);
            Assert.Equal(entries.Count, state.EntryCount);
            Assert.Equal(deviceId, state.DeviceId);
            Assert.Equal("Test workstation", state.DeviceName);
            Assert.Empty(state.Blobs);

            var applied = await sync.ApplyAsync(state);
            Assert.Equal("completed", applied.Status);
            Assert.Equal(entries.Count, applied.AppliedCount);
            Assert.Equal(0, applied.ConflictedCount);
            Assert.Equal(0, applied.RefusedCount);
            Assert.All(applied.Entries, e => Assert.Equal("applied", e.Status));
            Assert.Equal(annotationId, applied.Entries.Single(e => e.Operation == (int)SyncOperationKind.AnnotationAdded).ServerEntityId);
            Assert.Equal(chatId, applied.Entries.Single(e => e.Operation == (int)SyncOperationKind.ChatMessageAdded).ServerEntityId);
            Assert.Equal(referenceId, applied.Entries.Single(e => e.Operation == (int)SyncOperationKind.ReferenceAdded).ServerEntityId);

            var field = (await TestJson.Get(rig.Admin, $"/api/documents/{caseId}/index-data")).GetProperty("fields").EnumerateArray()
                .Single(f => f.GetProperty("fieldDefinitionId").GetGuid() == caseNumberField);
            Assert.Equal(["C-2"], field.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
            Assert.Contains("urgent", (await TestJson.Get(rig.Admin, $"/api/documents/{docId}/tags"))
                .GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            Assert.Contains((await TestJson.Get(rig.Admin, $"/api/documents/{docId}/versions/{versionId}/annotations"))
                .GetProperty("annotations").EnumerateArray(), a => a.GetProperty("id").GetGuid() == annotationId && a.GetProperty("text").GetString() == "Offline note");
            Assert.Contains((await TestJson.Get(rig.Admin, $"/api/documents/{docId}/chat"))
                .GetProperty("messages").EnumerateArray(), m => m.GetProperty("id").GetGuid() == chatId && m.GetProperty("body").GetString() == "Hello offline");
            Assert.Contains((await TestJson.Get(rig.Admin, $"/api/documents/{rig.RepoId}/references"))
                .GetProperty("references").EnumerateArray(), r => r.GetProperty("referenceId").GetGuid() == referenceId && r.GetProperty("id").GetGuid() == targetId);
            using (var deleted = await rig.Admin.GetAsync($"/api/documents/{toDeleteId}"))
            {
                Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
            }

            // The audit trail carries structured offline provenance and the batch summary.
            using (var scope = _factory.Services.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = rig.TenantId;
                var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
                var tagsUpdated = await db.AuditEvents.SingleAsync(e => e.Action == "Document.TagsUpdated" && e.TargetId == docId);
                Assert.Equal("offlineSync", tagsUpdated.Origin);
                Assert.Equal(batch.Header.BatchId, tagsUpdated.SyncBatchId);
                Assert.Equal(deviceId, tagsUpdated.SyncDeviceId);
                Assert.Equal("Test workstation", tagsUpdated.SyncDeviceName);
                Assert.Equal(batch.Header.CertificateThumbprint, tagsUpdated.SyncCertificateThumbprint);
                var summary = await db.AuditEvents.SingleAsync(e => e.Action == "OfflineSync.BatchApplied" && e.SyncBatchId == batch.Header.BatchId);
                Assert.Contains("applied 6", summary.Details, StringComparison.Ordinal);
            }

            // Retrying the same signed batch is idempotent: the same state comes back and nothing is applied twice.
            var (resumed, createdAgain) = await sync.CreateOrResumeAsync(batch);
            Assert.False(createdAgain);
            Assert.Equal("completed", resumed.Status);
            Assert.Equal(entries.Count, resumed.AppliedCount);
            Assert.Single((await TestJson.Get(rig.Admin, $"/api/documents/{docId}/versions/{versionId}/annotations"))
                .GetProperty("annotations").EnumerateArray(), a => a.GetProperty("text").GetString() == "Offline note");
            Assert.Single((await TestJson.Get(rig.Admin, $"/api/documents/{docId}/chat"))
                .GetProperty("messages").EnumerateArray(), m => m.GetProperty("body").GetString() == "Hello offline");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Conflicts_are_item_wise_and_retrying_re_evaluates_them()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));

            var caseNumberField = await FieldIdAsync(rig.TenantId, TestModule.TestModule.CaseMaskId, "Case number");
            var registerId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Register {Guid.NewGuid():N}", maskId = TestModule.TestModule.RegisterMaskId })).GetProperty("id").GetGuid();
            var caseId = (await TestJson.Post(rig.Admin, $"/api/documents/{registerId}/children", new
            {
                name = "Conflict case",
                maskId = TestModule.TestModule.CaseMaskId,
                fields = new[] { new { fieldDefinitionId = caseNumberField, values = new[] { "C-base" } } },
            })).GetProperty("id").GetGuid();

            var entries = new List<SyncJournalEntry>();
            var now = DateTimeOffset.UtcNow;
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: caseId, FieldDefinitionId: caseNumberField),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.IndexField(["C-base"])),
                new IndexFieldPayload(["C-local"]), authoredAt: now));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: caseId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "clean")),
                new TagPayload("clean"), authoredAt: now.AddSeconds(1)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: caseId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "waiting")),
                new TagPayload("waiting"), dependencies: [1], authoredAt: now.AddSeconds(2)));

            // The server changes the indexed field (a different item from the tag): the field conflicts, the
            // unrelated tag still applies, and the tag depending on the conflicted field waits.
            await TestJson.Put(rig.Admin, $"/api/documents/{caseId}/index-data",
                new { fields = new[] { new { fieldDefinitionId = caseNumberField, values = new[] { "C-server" } } } });

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var (state, _) = await sync.CreateOrResumeAsync(batch);
            var first = await sync.ApplyAsync(state);
            Assert.Equal("active", first.Status);
            Assert.Equal(1, first.AppliedCount);
            Assert.Equal(1, first.ConflictedCount);
            Assert.Equal(1, first.WaitingCount);
            var fieldResult = first.Entries.Single(e => e.Sequence == 1);
            Assert.Equal("conflicted", fieldResult.Status);
            Assert.NotNull(fieldResult.Conflict);
            Assert.Equal("indexField", fieldResult.Conflict!.Kind);
            Assert.Equal(["C-server"], fieldResult.Conflict.Values);
            Assert.Equal("applied", first.Entries.Single(e => e.Sequence == 2).Status);
            Assert.Equal("waiting", first.Entries.Single(e => e.Sequence == 3).Status);

            // Server returns the field to the base state; re-applying the same signed batch re-evaluates conflicts
            // and the waiting dependant, and completes without a new signature.
            await TestJson.Put(rig.Admin, $"/api/documents/{caseId}/index-data",
                new { fields = new[] { new { fieldDefinitionId = caseNumberField, values = new[] { "C-base" } } } });
            var second = await sync.ApplyAsync(first);
            Assert.Equal("completed", second.Status);
            Assert.Equal(3, second.AppliedCount);
            Assert.Equal(0, second.ConflictedCount);
            Assert.Equal(0, second.WaitingCount);
            var tags = (await TestJson.Get(rig.Admin, $"/api/documents/{caseId}/tags")).GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToList();
            Assert.Contains("clean", tags);
            Assert.Contains("waiting", tags);
            var field = (await TestJson.Get(rig.Admin, $"/api/documents/{caseId}/index-data")).GetProperty("fields").EnumerateArray()
                .Single(f => f.GetProperty("fieldDefinitionId").GetGuid() == caseNumberField);
            Assert.Equal(["C-local"], field.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Blobs_stage_and_verify_policy_and_batch_immutability_are_enforced()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var docId = await CreateDocumentAsync(rig, "Stage document", "stage");
            var bytes = Encoding.UTF8.GetBytes("staged blob bytes");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var now = DateTimeOffset.UtcNow;
            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: docId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "staged")),
                new TagPayload("staged"), authoredAt: now));
            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var declarations = new[] { new OfflineSyncBlobDeclaration(sha, bytes.Length, "text/plain") };

            var (state, created) = await sync.CreateOrResumeAsync(batch, declarations);
            Assert.True(created);
            var blob = Assert.Single(state.Blobs);
            Assert.False(blob.Received);
            Assert.False(string.IsNullOrEmpty(blob.UploadUrl));
            Assert.False(string.IsNullOrEmpty(blob.ConfirmHref));
            using (var head = await rig.Admin.SendAsync(new HttpRequestMessage(HttpMethod.Head, state.SelfHref)))
            {
                Assert.Equal(HttpStatusCode.NoContent, head.StatusCode);
            }

            // Apply before the declared blob is received is refused.
            using (var missing = await rig.Admin.PostAsync(state.ApplyHref, null))
            {
                Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
                Assert.Contains("OFFLINE_SYNC_BLOBS_MISSING", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            // A wrong upload is rejected at confirmation and the staged object removed; a correct retry confirms.
            using (var wrong = new HttpClient())
            {
                (await wrong.PutAsync(blob.UploadUrl!, new ByteArrayContent([1, 2, 3]))).EnsureSuccessStatusCode();
            }

            await ExpectRefusalAsync(await rig.Admin.PutAsync(blob.ConfirmHref, null),
                HttpStatusCode.BadRequest, "OFFLINE_SYNC_BLOB_MISMATCH");
            var afterCurrent = await sync.RefreshAsync(state);
            var refreshedBlob = Assert.Single(afterCurrent.Blobs);
            using (var correctUpload = new HttpClient())
            {
                (await correctUpload.PutAsync(refreshedBlob.UploadUrl!, new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
            }

            var uploaded = await sync.UploadMissingBlobsAsync(afterCurrent,
                (b, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)));
            Assert.True(Assert.Single(uploaded.Blobs).Received);
            // Repeating the confirmation is idempotent while the blob is received.
            using (var repeated = await rig.Admin.PutAsync(blob.ConfirmHref, null))
            {
                Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
                Assert.True((await TestJson.Read(repeated)).GetProperty("blobs")[0].GetProperty("received").GetBoolean());
            }
            var applied = await sync.ApplyAsync(uploaded);
            Assert.Equal("completed", applied.Status);
            Assert.Equal(1, applied.AppliedCount);

            // The same batch id with a changed selection/signature is an immutable-batch conflict.
            var changedEntries = new List<SyncJournalEntry>();
            changedEntries.Add(SyncJournal.Next(changedEntries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: docId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "other")),
                new TagPayload("other"), authoredAt: now));
            var changed = await new OfflineBatchSigner(signingKey).SignAsync(batch.Header.JournalId, changedEntries, batchId: batch.Header.BatchId);
            await ExpectRefusalAsync(await CreateWithClientAsync(rig.Admin, changed),
                HttpStatusCode.Conflict, "OFFLINE_SYNC_BATCH_CONFLICT");

            // Turning write-back off refuses new batches until re-enabled.
            await SetWriteBackAllowedAsync(rig.Admin, false);
            var refusedBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), changedEntries);
            await ExpectRefusalAsync(await CreateWithClientAsync(rig.Admin, refusedBatch),
                HttpStatusCode.Forbidden, "OFFLINE_WRITE_BACK_DISABLED");
            await SetWriteBackAllowedAsync(rig.Admin, true);
            var (reopened, _) = await sync.CreateOrResumeAsync(refusedBatch);
            Assert.Equal("active", reopened.Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Updates_deletes_and_invalid_operations_are_item_wise()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var docId = await CreateDocumentAsync(rig, "Update document", "content");
            var versionId = await CurrentVersionAsync(rig, docId);
            var targetId = await CreateDocumentAsync(rig, "Reference target", "target");
            var note = await TestJson.Post(rig.Admin, $"/api/documents/{docId}/versions/{versionId}/annotations",
                new { pageIndex = 0, positionX = 0.25, positionY = 0.4, text = "Original", color = "#FFEB3B" });
            var annotationId = note.GetProperty("id").GetGuid();
            var baseAnnotation = AnnotationFingerprint(note);
            var createdReference = await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/references", new { targetId });
            var referenceId = createdReference.GetProperty("referenceId").GetGuid();
            var now = DateTimeOffset.UtcNow;
            var payloadOne = new AnnotationPayload(0, 0, 0.25, 0.4, null, null, null, "Updated", "#FFEB3B");
            var payloadTwo = payloadOne with { Text = "Updated twice" };

            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.AnnotationUpdated,
                new SyncJournalTarget(DocumentId: docId, VersionId: versionId, AnnotationId: annotationId),
                new SyncJournalBase(ItemFingerprint: baseAnnotation), payloadOne, authoredAt: now));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.AnnotationUpdated,
                new SyncJournalTarget(DocumentId: docId, VersionId: versionId, AnnotationId: annotationId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Annotation(payloadOne)), payloadTwo,
                dependencies: [1], authoredAt: now.AddSeconds(1)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: docId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "temp")),
                new TagPayload("temp"), authoredAt: now.AddSeconds(2)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagRemoved,
                new SyncJournalTarget(DocumentId: docId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(true, "temp")),
                new TagPayload("temp"), dependencies: [3], authoredAt: now.AddSeconds(3)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.ReferenceRemoved,
                new SyncJournalTarget(ParentId: rig.RepoId, ReferenceId: referenceId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Reference(true, targetId)),
                new SyncEmptyPayload(), authoredAt: now.AddSeconds(4)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.AnnotationDeleted,
                new SyncJournalTarget(DocumentId: docId, VersionId: versionId, AnnotationId: annotationId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Annotation(payloadTwo)),
                new SyncEmptyPayload(), dependencies: [2], authoredAt: now.AddSeconds(5)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewFolder,
                new SyncJournalTarget(DocumentId: Guid.NewGuid()),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new NewFolderPayload("invalid"), authoredAt: now.AddSeconds(6)));

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var (state, _) = await sync.CreateOrResumeAsync(batch);
            var applied = await sync.ApplyAsync(state);
            Assert.Equal("active", applied.Status);
            Assert.Equal(6, applied.AppliedCount);
            Assert.Equal(1, applied.RefusedCount);
            var refused = applied.Entries.Single(e => e.Sequence == 7);
            Assert.Equal("refused", refused.Status);
            Assert.Equal("OFFLINE_SYNC_INVALID_ENTRY", refused.ErrorCode);
            Assert.Empty((await TestJson.Get(rig.Admin, $"/api/documents/{docId}/versions/{versionId}/annotations"))
                .GetProperty("annotations").EnumerateArray());
            Assert.DoesNotContain("temp", (await TestJson.Get(rig.Admin, $"/api/documents/{docId}/tags"))
                .GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            Assert.Empty((await TestJson.Get(rig.Admin, $"/api/documents/{rig.RepoId}/references"))
                .GetProperty("references").EnumerateArray());

            // A second apply skips the applied items and re-evaluates the refused one; nothing changes.
            var again = await sync.ApplyAsync(applied);
            Assert.Equal(6, again.AppliedCount);
            Assert.Equal(1, again.RefusedCount);
            Assert.Equal("refused", again.Entries.Single(e => e.Sequence == 7).Status);

            // An entry whose dependency is not part of the signed selection waits with a stable code.
            var waitingBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), [entries[3]]);
            var (waitingState, _) = await sync.CreateOrResumeAsync(waitingBatch);
            var waitingApplied = await sync.ApplyAsync(waitingState);
            Assert.Equal(1, waitingApplied.WaitingCount);
            var waited = waitingApplied.Entries.Single();
            Assert.Equal("waiting", waited.Status);
            Assert.Equal("OFFLINE_SYNC_DEPENDENCY_WAITING", waited.ErrorCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Proposed_ids_collision_maps_and_the_idempotency_ledger_prevents_a_second_apply()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var docId = await CreateDocumentAsync(rig, "Collision document", "content");
            var versionId = await CurrentVersionAsync(rig, docId);
            var existing = await TestJson.Post(rig.Admin, $"/api/documents/{docId}/versions/{versionId}/annotations",
                new { pageIndex = 0, positionX = 0.25, positionY = 0.4, text = "Original", color = "#FFEB3B" });
            var occupiedId = existing.GetProperty("id").GetGuid();
            var now = DateTimeOffset.UtcNow;
            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
                new SyncJournalTarget(DocumentId: docId, VersionId: versionId, AnnotationId: occupiedId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new AnnotationPayload(0, 0, 0.3, 0.5, null, null, null, "Collision", "#8BC34A"), authoredAt: now));
            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var (state, _) = await sync.CreateOrResumeAsync(batch);
            var applied = await sync.ApplyAsync(state);
            var mappedId = applied.Entries.Single().ServerEntityId;
            Assert.NotNull(mappedId);
            Assert.NotEqual(occupiedId, mappedId);
            var annotations = (await TestJson.Get(rig.Admin, $"/api/documents/{docId}/versions/{versionId}/annotations"))
                .GetProperty("annotations").EnumerateArray().ToList();
            Assert.Equal(2, annotations.Count);
            Assert.Contains(annotations, a => a.GetProperty("id").GetGuid() == occupiedId && a.GetProperty("text").GetString() == "Original");
            Assert.Contains(annotations, a => a.GetProperty("id").GetGuid() == mappedId && a.GetProperty("text").GetString() == "Collision");

            // The same idempotency key in a new signed batch is answered from the ledger, not applied again.
            var secondBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), [entries[0]]);
            var (secondState, _) = await sync.CreateOrResumeAsync(secondBatch);
            var second = await sync.ApplyAsync(secondState);
            Assert.Equal("completed", second.Status);
            Assert.Equal(mappedId, second.Entries.Single().ServerEntityId);
            Assert.Equal(2, (await TestJson.Get(rig.Admin, $"/api/documents/{docId}/versions/{versionId}/annotations"))
                .GetProperty("annotations").GetArrayLength());

            // A reply created in the same batch resolves its client-proposed parent id through the batch mapping.
            var rootId = Guid.CreateVersion7();
            var replyId = Guid.CreateVersion7();
            var chatEntries = new List<SyncJournalEntry>();
            chatEntries.Add(SyncJournal.Next(chatEntries, Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                new SyncJournalTarget(DocumentId: docId, ChatMessageId: rootId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new ChatMessagePayload("Root message"), authoredAt: now.AddSeconds(10)));
            chatEntries.Add(SyncJournal.Next(chatEntries, Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                new SyncJournalTarget(DocumentId: docId, ChatMessageId: replyId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new ChatMessagePayload("Reply under root", rootId), dependencies: [1], authoredAt: now.AddSeconds(11)));
            var chatBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), chatEntries);
            var (chatState, _) = await sync.CreateOrResumeAsync(chatBatch);
            var chatApplied = await sync.ApplyAsync(chatState);
            Assert.Equal("completed", chatApplied.Status);
            Assert.Equal(2, chatApplied.AppliedCount);
            var messages = (await TestJson.Get(rig.Admin, $"/api/documents/{docId}/chat"))
                .GetProperty("messages").EnumerateArray().ToList();
            Assert.Contains(messages, m => m.GetProperty("id").GetGuid() == replyId && m.GetProperty("parentMessageId").GetGuid() == rootId);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Expired_batches_are_refused_and_the_claiming_sweep_removes_them_with_their_staged_blobs()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var docId = await CreateDocumentAsync(rig, "Expiry document", "expiry");
            var bytes = Encoding.UTF8.GetBytes("expired staged blob bytes");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: docId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "expired")),
                new TagPayload("expired"), authoredAt: DateTimeOffset.UtcNow));
            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var declarations = new[] { new OfflineSyncBlobDeclaration(sha, bytes.Length, "text/plain") };

            var (state, _) = await sync.CreateOrResumeAsync(batch, declarations);
            var staged = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)));
            Assert.True(Assert.Single(staged.Blobs).Received);

            Guid userId;
            using (var scope = _factory.Services.CreateScope())
            {
                var accessor = scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>();
                accessor.TenantId = rig.TenantId;
                var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
                var row = await db.OfflineSyncBatches.SingleAsync(b => b.BatchId == batch.Header.BatchId);
                userId = row.UserId!.Value;
                row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                await db.SaveChangesAsync();
            }

            var key = ObjectKeyPrefixes.OfflineSyncUploads(rig.TenantId, userId) + $"{batch.Header.BatchId:N}/{sha}";
            using (var scope = _factory.Services.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = rig.TenantId;
                Assert.True(await scope.ServiceProvider.GetRequiredService<IObjectStorageClient>().ExistsAsync(key));
            }

            await ExpectRefusalAsync(await rig.Admin.GetAsync(state.SelfHref), HttpStatusCode.Gone, "OFFLINE_SYNC_BATCH_EXPIRED");
            using (var apply = await rig.Admin.PostAsync(state.ApplyHref, null))
            {
                Assert.Equal(HttpStatusCode.Gone, apply.StatusCode);
                Assert.Contains("OFFLINE_SYNC_BATCH_EXPIRED", await apply.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            var swept = await _factory.Services.GetRequiredService<OfflineSyncBatchSweepWorker>()
                .SweepAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.True(swept >= 1);

            using (var scope = _factory.Services.CreateScope())
            {
                var accessor = scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>();
                accessor.TenantId = rig.TenantId;
                var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
                var row = await db.OfflineSyncBatches.IgnoreQueryFilters().SingleOrDefaultAsync(b => b.BatchId == batch.Header.BatchId);
                Assert.Null(row);
                Assert.False(await db.OfflineSyncBatchBlobs.IgnoreQueryFilters().AnyAsync(b => b.Sha256 == sha && b.TenantId == rig.TenantId));
                Assert.False(await scope.ServiceProvider.GetRequiredService<IObjectStorageClient>().ExistsAsync(key));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    private async Task<(MemorySigningKey Key, Guid DeviceId)> EnrollOfflineSigningAsync(Rig rig)
    {
        await SetCertificateSettingsAsync(rig, selfService: false, parent: rig.RepoId);
        await SetOfflineSigningSettingsAsync(rig.Admin, selfService: false, offlineSigning: true, rig.RepoId);
        var deviceId = Guid.NewGuid();
        using var rsa = RSA.Create(2048);
        var pem = SigningCertificate("sync-admin", rig.AdminEmail, rsa);
        var holding = Holding(pem, rsa);
        await TestJson.Post(rig.Admin, "/api/certificates", new
        {
            certificatePem = pem,
            label = "Sync key",
            purpose = "offlineSigning",
            deviceId,
            deviceName = "Test workstation",
        });
        return (new MemorySigningKey(holding, deviceId), deviceId);
    }

    private async Task<Guid> CreateDocumentAsync(Rig rig, string name, string content)
    {
        var docId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children", new { name = $"{name} {Guid.NewGuid():N}" }))
            .GetProperty("id").GetGuid();
        // A PDF original: the write-back tests annotate these documents, and annotations apply only where native (ADR 1268).
        var created = await TestJson.Post(rig.Admin, $"/api/documents/{docId}/versions", new { fileExtension = ".pdf" });
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes(content)))).EnsureSuccessStatusCode();
        }

        await TestJson.Put(rig.Admin, $"/api/documents/{docId}/versions/{created.GetProperty("id").GetGuid()}", new { allowDuplicate = true });
        return docId;
    }

    private static string AnnotationFingerprint(JsonElement annotation)
    {
        var textStyle = annotation.TryGetProperty("textStyle", out var style) && style.ValueKind == JsonValueKind.Object
            ? new AnnotationTextStylePayload(
                style.TryGetProperty("fontFamily", out var family) && family.ValueKind == JsonValueKind.String ? family.GetString() : null,
                style.TryGetProperty("fontSizePx", out var px) && px.TryGetInt32(out var pxValue) ? pxValue : null,
                style.TryGetProperty("sizeBasis", out var basis) && basis.TryGetInt32(out var basisValue) ? basisValue : null,
                style.TryGetProperty("bold", out var bold) && bold.ValueKind == JsonValueKind.True,
                style.TryGetProperty("italic", out var italic) && italic.ValueKind == JsonValueKind.True,
                style.TryGetProperty("underline", out var underline) && underline.ValueKind == JsonValueKind.True,
                style.TryGetProperty("strikethrough", out var strike) && strike.ValueKind == JsonValueKind.True)
            : null;
        return OfflineSyncFingerprint.Annotation(
            annotation.GetProperty("pageIndex").GetInt32(),
            annotation.GetProperty("kind").GetInt32(),
            annotation.GetProperty("positionX").GetDouble(),
            annotation.GetProperty("positionY").GetDouble(),
            annotation.TryGetProperty("width", out var width) && width.ValueKind == JsonValueKind.Number ? width.GetDouble() : null,
            annotation.TryGetProperty("height", out var height) && height.ValueKind == JsonValueKind.Number ? height.GetDouble() : null,
            annotation.TryGetProperty("points", out var points) && points.ValueKind == JsonValueKind.String ? points.GetString() : null,
            annotation.GetProperty("text").GetString() ?? string.Empty,
            annotation.GetProperty("color").GetString() ?? string.Empty,
            textStyle);
    }

    private async Task<Guid> CurrentVersionAsync(Rig rig, Guid documentId)
    {
        var versions = await TestJson.Get(rig.Admin, $"/api/documents/{documentId}/versions");
        var array = versions.ValueKind == JsonValueKind.Array ? versions : versions.GetProperty("versions");
        return array.EnumerateArray().First().GetProperty("id").GetGuid();
    }

    private static async Task<string> DocumentEtagAsync(Rig rig, Guid documentId)
    {
        using var response = await rig.Admin.GetAsync($"/api/documents/{documentId}/index-data");
        response.EnsureSuccessStatusCode();
        return response.Headers.ETag?.Tag ?? throw new InvalidOperationException("No ETag on index-data.");
    }

    private async Task<Guid> FieldIdAsync(Guid tenantId, Guid maskId, string name)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        return await db.MaskVersions.Where(v => v.MaskId == maskId && v.IsCurrent)
            .Join(db.FieldDefinitions, v => v.Id, f => f.MaskVersionId, (v, f) => f)
            .Where(f => f.Name == name).Select(f => f.Id).SingleAsync();
    }

    private static async Task<HttpResponseMessage> CreateWithClientAsync(HttpClient client, OfflineSignedBatch batch)
    {
        var root = Links(await TestJson.Get(client, "/api"));
        var body = new Dictionary<string, object?>
        {
            ["header"] = batch.Header,
            ["algorithm"] = batch.Algorithm,
            ["signature"] = batch.Signature,
            ["entries"] = batch.Entries,
        };
        return await client.PostAsJsonAsync(root["offlineSyncBatches"], body);
    }

    private static async Task SetWriteBackAllowedAsync(HttpClient client, bool allowed)
    {
        var settings = await TestJson.Get(client, "/api/offline-cache-policy");
        var href = Links(settings)["self"];
        using var read = await client.GetAsync(href);
        await TestJson.Read(read);
        using var write = await PutWithTagAsync(client, href, new
        {
            allowed = settings.GetProperty("allowed").GetBoolean(),
            notifications = settings.GetProperty("notifications").GetBoolean(),
            openedDocuments = settings.GetProperty("openedDocuments").GetBoolean(),
            chosenFolders = settings.GetProperty("chosenFolders").GetBoolean(),
            unlockMode = settings.GetProperty("unlockMode").GetString(),
            refreshMode = settings.GetProperty("refreshMode").GetString(),
            maxUnlockedMinutes = settings.GetProperty("maxUnlockedMinutes").GetInt32(),
            pinOncePerSession = settings.GetProperty("pinOncePerSession").GetBoolean(),
            writeBackAllowed = allowed,
        }, read.Headers.ETag!.Tag);
        await TestJson.Read(write);
    }

    [Fact]
    public async Task Offline_chat_edit_applies_from_base_and_reports_a_conflict_when_the_server_message_changed()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var docId = await CreateDocumentAsync(rig, "Chat edit road", "chat content");
            var posted = await TestJson.Post(rig.Admin, $"/api/documents/{docId}/chat", new { body = "Original" });
            var messageId = posted.GetProperty("id").GetGuid();
            var originalFingerprint = OfflineSyncFingerprint.ChatMessage("Original", null);

            // A stale-base edit is a chat conflict carrying the server's current body.
            var selfHref = posted.GetProperty("links").EnumerateArray()
                .Single(l => l.GetProperty("rel").GetString() == "self").GetProperty("href").GetString()!;
            var etag = posted.GetProperty("etag").GetString()!;
            using (var serverEdit = await PutWithTagAsync(rig.Admin, selfHref, new { body = "Edited on server" }, $"\"{etag}\""))
            {
                await TestJson.Read(serverEdit);
            }

            var now = DateTimeOffset.UtcNow;
            var staleEntries = new List<SyncJournalEntry>();
            staleEntries.Add(SyncJournal.Next(staleEntries, Guid.NewGuid(), SyncOperationKind.ChatMessageEdited,
                new SyncJournalTarget(DocumentId: docId, ChatMessageId: messageId),
                new SyncJournalBase(ItemFingerprint: originalFingerprint),
                new ChatMessagePayload("Offline edit"), authoredAt: now));
            var staleBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), staleEntries);
            var (staleState, _) = await sync.CreateOrResumeAsync(staleBatch);
            var staleApplied = await sync.ApplyAsync(staleState);
            Assert.Equal(1, staleApplied.ConflictedCount);
            var conflict = Assert.Single(staleApplied.Entries).Conflict!;
            Assert.Equal("chat", conflict.Kind);
            Assert.Equal("Edited on server", conflict.Body);

            // Based on the server's current body, the edit applies and leaves both earlier texts in the history.
            var freshEntries = new List<SyncJournalEntry>();
            freshEntries.Add(SyncJournal.Next(freshEntries, Guid.NewGuid(), SyncOperationKind.ChatMessageEdited,
                new SyncJournalTarget(DocumentId: docId, ChatMessageId: messageId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.ChatMessage("Edited on server", null)),
                new ChatMessagePayload("Offline edit"), authoredAt: now.AddSeconds(1)));
            var freshBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), freshEntries);
            var (freshState, _) = await sync.CreateOrResumeAsync(freshBatch);
            var freshApplied = await sync.ApplyAsync(freshState);
            Assert.Equal(1, freshApplied.AppliedCount);
            Assert.Equal(0, freshApplied.ConflictedCount);

            var history = await TestJson.Get(rig.Admin, $"/api/documents/{docId}/chat/{messageId}/revisions");
            var revisions = history.GetProperty("revisions").EnumerateArray().Select(r => r.GetProperty("body").GetString()).ToList();
            Assert.Equal(["Original", "Edited on server", "Offline edit"], revisions);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }
}
