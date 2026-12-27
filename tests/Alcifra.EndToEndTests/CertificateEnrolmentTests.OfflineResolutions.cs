using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Alcifra.EndToEndTests;

// Offline write-back slice 5 (ADR 1230): conflict resolutions, duplicate-content overrides and merge, and
// re-targeting re-submitted through existing server operations against the live API.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task Duplicate_merge_into_existing_document_applies_selected_items_and_reports_candidates()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        var directory = Directory.CreateTempSubdirectory("offline-merge-").FullName;
        try
        {
            var rig = await RigAsync(vendorKey);
            await _factory.GrantTenantAdminAsync(rig.AdminEmail);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var core = ApiCore.Over(rig.Admin);
            var sync = new OfflineSyncClient(core);

            var mask = await TestJson.Post(rig.Admin, "/api/masks", new
            {
                name = $"Merge case {Guid.NewGuid():N}"[..24],
                fields = new object[] { new { name = "Case", dataType = 0, isRequired = false, isList = false } },
            });
            var maskId = mask.GetProperty("id").GetGuid();
            var maskVersionId = await CurrentMaskVersionIdAsync(rig.TenantId, maskId);
            var fieldId = mask.GetProperty("fields")[0].GetProperty("id").GetGuid();

            var duplicateBytes = Encoding.UTF8.GetBytes("duplicate content for merge");
            var duplicateSha = Convert.ToHexStringLower(SHA256.HashData(duplicateBytes));
            var candidateId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Existing candidate {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            using (var setMask = await PutWithTagAsync(rig.Admin, $"/api/documents/{candidateId}/mask",
                new { maskId }, await DocumentEtagAsync(rig, candidateId)))
            {
                setMask.EnsureSuccessStatusCode();
            }

            // A PDF original: the merged annotation below applies only where native (ADR 1268).
            var candidateVersion = await AddVersionAsync(rig, candidateId, Encoding.UTF8.GetString(duplicateBytes), ".pdf");
            var candidateVersionId = candidateVersion.GetProperty("id").GetGuid();
            await TestJson.Put(rig.Admin, $"/api/documents/{candidateId}/tags", new { tags = new[] { "existing-tag" } });
            using (var setField = await PutWithTagAsync(rig.Admin, $"/api/documents/{candidateId}/index-data",
                new { fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "old case" } } } },
                await DocumentEtagAsync(rig, candidateId)))
            {
                setField.EnsureSuccessStatusCode();
            }

            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(OfflineStoreSnapshot(maskId, maskVersionId, fieldId, "Case")), directory, "Duplicate merge");
            var proposedDoc = Guid.CreateVersion7();
            var proposedVersion = Guid.CreateVersion7();
            var proposedAnnotation = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            var source = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: proposedDoc, ParentId: rig.RepoId, VersionId: proposedVersion), null,
                new NewDocumentPayload("Local duplicate", MaskVersionId: maskVersionId, Sha256: duplicateSha, FileExtension: ".pdf"),
                authoredAt: now);
            var tag = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: proposedDoc),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "merge-tag")),
                new TagPayload("merge-tag"), dependencies: [source.Sequence], authoredAt: now.AddSeconds(1));
            var field = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: proposedDoc, FieldDefinitionId: fieldId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.IndexField([])),
                new IndexFieldPayload(["new case"]), dependencies: [source.Sequence], authoredAt: now.AddSeconds(2));
            var annotation = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
                new SyncJournalTarget(DocumentId: proposedDoc, VersionId: proposedVersion, AnnotationId: proposedAnnotation),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new AnnotationPayload(0, 0, 0.25, 0.4, null, null, null, "Merged note", "#FFEB3B"),
                dependencies: [source.Sequence], authoredAt: now.AddSeconds(3));

            var firstEntries = await store.ReadJournalAsync();
            var firstBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), firstEntries);
            var declaration = new[] { new OfflineSyncBlobDeclaration(duplicateSha, duplicateBytes.Length, "application/pdf") };
            var (state, _) = await sync.CreateOrResumeAsync(firstBatch, declaration);
            var uploaded = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(duplicateBytes)));
            var first = await sync.ApplyAsync(uploaded);

            var conflictEntry = first.Entries.Single(e => e.Sequence == source.Sequence);
            Assert.Equal("conflicted", conflictEntry.Status);
            Assert.Equal("content", conflictEntry.Conflict!.Kind);
            var candidate = Assert.Single(conflictEntry.Conflict.Duplicates!, d => d.Id == candidateId);
            Assert.Equal($"/api/documents/{candidateId}", candidate.Href);

            var candidateState = await OfflineDuplicateCandidateState.LoadAsync(core, candidate.Href!);
            Assert.Equal(candidateId, candidateState.DocumentId);
            Assert.Equal(candidateVersionId, candidateState.CurrentVersionId);
            Assert.Equal(["old case"], candidateState.FieldValuesByName["Case"]);
            Assert.Contains("existing-tag", candidateState.Tags);

            var plan = await OfflineDuplicateMerge.ApplyAsync(
                store, await OfflineSyncBaseState.OpenAsync(store.Base), source.IdempotencyKey,
                conflictEntry.Conflict, candidateState,
                [tag.IdempotencyKey, field.IdempotencyKey, annotation.IdempotencyKey]);
            Assert.Empty(plan.Disabled);
            Assert.Equal(3, plan.MergedEntries.Count);
            Assert.Equal(3, plan.Journal.Count);
            Assert.All(plan.MergedEntries, e => Assert.Equal(candidateId, e.Target.DocumentId));

            var secondBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), plan.Journal);
            var (secondState, _) = await sync.CreateOrResumeAsync(secondBatch);
            var second = await sync.ApplyAsync(secondState);
            Assert.Equal("completed", second.Status);
            Assert.Equal(3, second.AppliedCount);

            var candidateTags = (await TestJson.Get(rig.Admin, $"/api/documents/{candidateId}/tags"))
                .GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToList();
            Assert.Contains("existing-tag", candidateTags);
            Assert.Contains("merge-tag", candidateTags);
            var indexData = await TestJson.Get(rig.Admin, $"/api/documents/{candidateId}/index-data");
            var caseField = indexData.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("fieldName").GetString() == "Case");
            Assert.Equal(["new case"], caseField.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
            var annotations = await TestJson.Get(rig.Admin, $"/api/documents/{candidateId}/versions/{candidateVersionId}/annotations");
            Assert.Contains(annotations.GetProperty("annotations").EnumerateArray(),
                a => a.GetProperty("text").GetString() == "Merged note");
            Assert.DoesNotContain(await ChildrenAsync(rig, rig.RepoId), d => d.GetProperty("id").GetGuid() == proposedDoc);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Duplicate_file_anyway_resolutions_apply_new_document_and_version()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        var directory = Directory.CreateTempSubdirectory("offline-duplicate-").FullName;
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var duplicateBytes = Encoding.UTF8.GetBytes("same content everywhere");
            var duplicateSha = Convert.ToHexStringLower(SHA256.HashData(duplicateBytes));
            await CreateDocumentAsync(rig, "Original content", Encoding.UTF8.GetString(duplicateBytes));

            var targetDoc = await CreateDocumentAsync(rig, "Version target", "base content");
            var targetVersionId = await CurrentVersionAsync(rig, targetDoc);
            var targetVersion = await VersionAsync(rig, targetDoc, targetVersionId);
            var targetVersionSha = targetVersion.GetProperty("sha256Hash").GetString();

            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(OfflineStoreSnapshot()), directory, "Duplicate override");
            var proposedDoc = Guid.CreateVersion7();
            var proposedVersion = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            var documentEntry = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: proposedDoc, ParentId: rig.RepoId, VersionId: proposedVersion), null,
                new NewDocumentPayload("Duplicate anyway", FileExtension: ".txt", Sha256: duplicateSha), authoredAt: now);
            var versionEntry = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: targetDoc, VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(VersionId: targetVersionId, Sha256: targetVersionSha),
                new NewVersionPayload(duplicateSha, ".txt"), authoredAt: now.AddSeconds(1));

            var firstEntries = await store.ReadJournalAsync();
            var firstBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), firstEntries);
            var declaration = new[] { new OfflineSyncBlobDeclaration(duplicateSha, duplicateBytes.Length, "text/plain") };
            var (state, _) = await sync.CreateOrResumeAsync(firstBatch, declaration);
            var uploaded = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(duplicateBytes)));
            var first = await sync.ApplyAsync(uploaded);
            Assert.Equal(2, first.ConflictedCount);
            var documentConflict = first.Entries.Single(e => e.Sequence == documentEntry.Sequence).Conflict!;
            var versionConflict = first.Entries.Single(e => e.Sequence == versionEntry.Sequence).Conflict!;
            Assert.Equal("content", documentConflict.Kind);
            Assert.Equal("content", versionConflict.Kind);
            Assert.All(documentConflict.Duplicates!, d => Assert.NotEqual(Guid.Empty, d.Id));
            Assert.All(documentConflict.Duplicates!, d => Assert.False(string.IsNullOrEmpty(d.Href)));

            var resolver = new OfflineSyncResolver(store);
            await resolver.FileDuplicateAsNewAsync(documentEntry.IdempotencyKey, documentConflict);
            await resolver.FileDuplicateAsNewAsync(versionEntry.IdempotencyKey, versionConflict);

            var secondEntries = await store.ReadJournalAsync();
            var secondBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), secondEntries);
            var (secondState, _) = await sync.CreateOrResumeAsync(secondBatch, declaration);
            var uploadedSecond = await sync.UploadMissingBlobsAsync(secondState,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(duplicateBytes)));
            var second = await sync.ApplyAsync(uploadedSecond);
            Assert.Equal("completed", second.Status);
            Assert.Equal(2, second.AppliedCount);

            var created = await ChildrenAsync(rig, rig.RepoId);
            Assert.Contains(created, d => d.GetProperty("id").GetGuid() == proposedDoc && d.GetProperty("name").GetString() == "Duplicate anyway");
            Assert.Single(await VersionsAsync(rig, proposedDoc));
            var targetVersions = await VersionsAsync(rig, targetDoc);
            Assert.Equal(2, targetVersions.Count);
            Assert.Contains(targetVersions, v => v.GetProperty("sha256Hash").GetString() == duplicateSha);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Refused_version_can_be_retargeted_as_a_new_document_and_applied()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        var directory = Directory.CreateTempSubdirectory("offline-retarget-").FullName;
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var bytes = Encoding.UTF8.GetBytes("rescued version content");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(OfflineStoreSnapshot()), directory, "Retarget");

            var entry = await store.AppendAsync(Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: Guid.NewGuid(), VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(), new NewVersionPayload(sha, ".txt", Comment: "rescued"));

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), await store.ReadJournalAsync());
            var declaration = new[] { new OfflineSyncBlobDeclaration(sha, bytes.Length, "text/plain") };
            var (state, _) = await sync.CreateOrResumeAsync(batch, declaration);
            var uploaded = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)));
            var first = await sync.ApplyAsync(uploaded);
            Assert.Equal(1, first.RefusedCount);
            Assert.Equal("DOCUMENT_NOT_FOUND", first.Entries.Single().ErrorCode);

            var resolver = new OfflineSyncResolver(store);
            var retargeted = await resolver.RetargetVersionAsNewDocumentAsync(entry.IdempotencyKey, rig.RepoId, "Rescued document");
            Assert.Equal(SyncOperationKind.NewDocument, retargeted.Operation);
            var secondBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), await store.ReadJournalAsync());
            var (secondState, _) = await sync.CreateOrResumeAsync(secondBatch, declaration);
            var uploadedSecond = await sync.UploadMissingBlobsAsync(secondState,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)));
            var second = await sync.ApplyAsync(uploadedSecond);
            Assert.Equal("completed", second.Status);
            Assert.Equal(1, second.AppliedCount);

            var created = await ChildrenAsync(rig, rig.RepoId);
            var documentId = created.Single(d => d.GetProperty("name").GetString() == "Rescued document").GetProperty("id").GetGuid();
            var versions = await VersionsAsync(rig, documentId);
            var version = Assert.Single(versions);
            Assert.Equal(sha, version.GetProperty("sha256Hash").GetString());
            Assert.Equal("rescued", version.GetProperty("comment").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private async Task<Guid> CurrentMaskVersionIdAsync(Guid tenantId, Guid maskId)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        return await db.MaskVersions.Where(v => v.MaskId == maskId && v.IsCurrent).Select(v => v.Id).SingleAsync();
    }

    private static byte[] OfflineStoreSnapshot(
        Guid? maskId = null, Guid? maskVersionId = null, Guid? fieldId = null, string fieldName = "Case")
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            object[] maskFields = fieldId is { } field
                ? [new { fieldDefinitionId = field, name = fieldName }]
                : [];
            var masks = maskId is { } id && maskVersionId is { } versionId
                ? JsonSerializer.Serialize(new object[]
                {
                    new
                    {
                        maskId = id,
                        version = new { maskVersionId = versionId, name = "Merge case", versionNumber = 1 },
                        fields = maskFields,
                    },
                })
                : "[]";
            Put("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
                offline = true,
            }));
            Put("masks/masks.json", masks);
            Put("sync/journal.jsonl", string.Empty);
        }

        return buffer.ToArray();
    }
}
