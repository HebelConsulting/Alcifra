using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Infrastructure.Persistence;
using MimeKit;
using MimeKit.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Alcifra.EndToEndTests;

// Offline write-back slice 4 (ADR 1230): new folders/documents/versions from staged blobs, proposed-id mappings,
// move/rename with base ETags, duplicate and base-version conflicts, and re-evaluation.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task New_items_map_proposed_ids_apply_content_and_case_moves_and_renames()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));

            var collisionFolderDoc = await CreateDocumentAsync(rig, "Collision folder", "collision-folder");
            var collisionDoc = await CreateDocumentAsync(rig, "Collision doc", "collision-doc");
            var collisionVersionId = await CurrentVersionAsync(rig, collisionFolderDoc);
            var renameDoc = await CreateDocumentAsync(rig, "Rename me", "rename-me");
            var moveDoc = await CreateDocumentAsync(rig, "Move me", "move-me");
            var renameEtag = await DocumentEtagAsync(rig, renameDoc);
            var moveEtag = await DocumentEtagAsync(rig, moveDoc);

            var versionDoc = await CreateDocumentAsync(rig, "Versioned doc", "version-base");
            var versionDocVersionId = await CurrentVersionAsync(rig, versionDoc);
            var versionDocVersion = await VersionAsync(rig, versionDoc, versionDocVersionId);
            var versionDocEtag = await DocumentEtagAsync(rig, versionDoc);

            var proposedFolder = collisionFolderDoc;   // occupied: the server must allocate a fresh folder id and map it
            var proposedDoc = collisionDoc;            // occupied: fresh document id, mapped
            var proposedVersion = collisionVersionId;  // occupied: fresh version id, mapped
            var proposedEmptyDoc = Guid.CreateVersion7();
            var proposedEmptyVersion = Guid.CreateVersion7();
            var proposedNewVersion = Guid.CreateVersion7();
            var annotationId = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;

            var docBytes = Encoding.UTF8.GetBytes("offline new document content");
            var docSha = Convert.ToHexStringLower(SHA256.HashData(docBytes));
            var emptyVersionBytes = Encoding.UTF8.GetBytes("first content of the empty document");
            var emptyVersionSha = Convert.ToHexStringLower(SHA256.HashData(emptyVersionBytes));
            var newVersionBytes = Encoding.UTF8.GetBytes("offline new version of an existing document");
            var newVersionSha = Convert.ToHexStringLower(SHA256.HashData(newVersionBytes));

            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewFolder,
                new SyncJournalTarget(DocumentId: proposedFolder, ParentId: rig.RepoId), null,
                new NewFolderPayload("Offline folder"), authoredAt: now));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: proposedDoc, ParentId: proposedFolder, VersionId: proposedVersion), null,
                // A PDF original: the annotation below applies only where native (ADR 1268).
                new NewDocumentPayload("Offline doc", FileExtension: ".pdf", Sha256: docSha, Comment: "initial",
                    DocumentDate: new DateOnly(2026, 12, 1), DocumentTime: new TimeOnly(9, 15)),
                dependencies: [1], authoredAt: now.AddSeconds(1)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: proposedDoc),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "offline-tag")),
                new TagPayload("offline-tag"), dependencies: [2], authoredAt: now.AddSeconds(2)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
                new SyncJournalTarget(DocumentId: proposedDoc, VersionId: proposedVersion, AnnotationId: annotationId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new AnnotationPayload(0, 0, 0.25, 0.4, null, null, null, "On the new doc", "#FFEB3B"),
                dependencies: [2], authoredAt: now.AddSeconds(3)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: proposedEmptyDoc, ParentId: proposedFolder), null,
                new NewDocumentPayload("Empty doc"), dependencies: [1], authoredAt: now.AddSeconds(4)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: proposedEmptyDoc, VersionId: proposedEmptyVersion),
                new SyncJournalBase(), new NewVersionPayload(emptyVersionSha, ".txt", Comment: "first file"),
                dependencies: [5], authoredAt: now.AddSeconds(5)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.Rename,
                new SyncJournalTarget(DocumentId: renameDoc), new SyncJournalBase(DocumentEtag: renameEtag),
                new RenamePayload("Offline renamed"), authoredAt: now.AddSeconds(6)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.Move,
                new SyncJournalTarget(DocumentId: moveDoc), new SyncJournalBase(DocumentEtag: moveEtag),
                new MovePayload(proposedFolder), dependencies: [1], authoredAt: now.AddSeconds(7)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: versionDoc, VersionId: proposedNewVersion),
                new SyncJournalBase(versionDocEtag, versionDocVersionId, versionDocVersion.GetProperty("sha256Hash").GetString()),
                new NewVersionPayload(newVersionSha, ".txt", new DateOnly(2026, 12, 2), new TimeOnly(10, 0), "second"),
                authoredAt: now.AddSeconds(8)));

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var declarations = new[]
            {
                new OfflineSyncBlobDeclaration(docSha, docBytes.Length, "application/pdf"),
                new OfflineSyncBlobDeclaration(emptyVersionSha, emptyVersionBytes.Length, "text/plain"),
                new OfflineSyncBlobDeclaration(newVersionSha, newVersionBytes.Length, "text/plain"),
            };
            var (state, _) = await sync.CreateOrResumeAsync(batch, declarations);
            var uploaded = await sync.UploadMissingBlobsAsync(state, (b, _) => Task.FromResult<Stream?>(
                new MemoryStream(b.Sha256 == docSha ? docBytes : b.Sha256 == emptyVersionSha ? emptyVersionBytes : newVersionBytes)));
            var applied = await sync.ApplyAsync(uploaded);

            Assert.Equal("completed", applied.Status);
            Assert.Equal(entries.Count, applied.AppliedCount);
            Assert.Equal(0, applied.ConflictedCount);
            Assert.Equal(0, applied.RefusedCount);

            var folderId = applied.Entries.Single(e => e.Sequence == 1).DocumentId!.Value;
            var docId = applied.Entries.Single(e => e.Sequence == 2).DocumentId!.Value;
            var docVersionId = applied.Entries.Single(e => e.Sequence == 2).ServerEntityId!.Value;
            var emptyDocId = applied.Entries.Single(e => e.Sequence == 5).DocumentId!.Value;
            var emptyVersionId = applied.Entries.Single(e => e.Sequence == 6).ServerEntityId!.Value;
            var existingVersionId = applied.Entries.Single(e => e.Sequence == 9).ServerEntityId!.Value;
            Assert.NotEqual(proposedFolder, folderId);
            Assert.NotEqual(proposedDoc, docId);
            Assert.NotEqual(proposedVersion, docVersionId);
            Assert.Equal(proposedEmptyDoc, emptyDocId);
            Assert.Equal(proposedEmptyVersion, emptyVersionId);

            var repoChildren = await ChildrenAsync(rig, rig.RepoId);
            Assert.Contains(repoChildren, d => d.GetProperty("id").GetGuid() == folderId && d.GetProperty("name").GetString() == "Offline folder");
            var folderChildren = await ChildrenAsync(rig, folderId);
            Assert.Contains(folderChildren, d => d.GetProperty("id").GetGuid() == docId && d.GetProperty("name").GetString() == "Offline doc");
            Assert.Contains(folderChildren, d => d.GetProperty("id").GetGuid() == emptyDocId && d.GetProperty("name").GetString() == "Empty doc");
            Assert.Contains(folderChildren, d => d.GetProperty("id").GetGuid() == moveDoc);

            var docVersions = await VersionsAsync(rig, docId);
            var docVersion = Assert.Single(docVersions);
            Assert.Equal(docVersionId, docVersion.GetProperty("id").GetGuid());
            Assert.Equal(docSha, docVersion.GetProperty("sha256Hash").GetString());
            Assert.Equal("initial", docVersion.GetProperty("comment").GetString());
            Assert.Equal("2026-12-01", docVersion.GetProperty("documentDate").GetString());
            Assert.Equal("09:15", docVersion.GetProperty("documentTime").GetString());
            Assert.Contains("offline-tag", (await TestJson.Get(rig.Admin, $"/api/documents/{docId}/tags"))
                .GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            Assert.Contains((await TestJson.Get(rig.Admin, $"/api/documents/{docId}/versions/{docVersionId}/annotations"))
                .GetProperty("annotations").EnumerateArray(), a => a.GetProperty("id").GetGuid() == annotationId);

            var emptyVersions = await VersionsAsync(rig, emptyDocId);
            var emptyVersion = Assert.Single(emptyVersions);
            Assert.Equal(emptyVersionId, emptyVersion.GetProperty("id").GetGuid());
            Assert.Equal(emptyVersionSha, emptyVersion.GetProperty("sha256Hash").GetString());
            Assert.Equal("first file", emptyVersion.GetProperty("comment").GetString());

            Assert.Equal("Offline renamed", (await TestJson.Get(rig.Admin, $"/api/documents/{renameDoc}")).GetProperty("name").GetString());
            var versionDocVersions = await VersionsAsync(rig, versionDoc);
            Assert.Equal(2, versionDocVersions.Count);
            var addedVersion = versionDocVersions.Single(v => v.GetProperty("id").GetGuid() == existingVersionId);
            Assert.Equal(newVersionSha, addedVersion.GetProperty("sha256Hash").GetString());
            Assert.Equal("second", addedVersion.GetProperty("comment").GetString());
            Assert.Equal("2026-12-02", addedVersion.GetProperty("documentDate").GetString());
            Assert.Equal("10:00", addedVersion.GetProperty("documentTime").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task A_note_created_offline_is_filed_under_the_note_mask_with_its_fields_and_eml_content()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));
            var personalId = (await TestJson.Post(rig.Admin, "/api/me/personal-repository", new { })).GetProperty("id").GetGuid();
            await TestJson.Post(rig.Admin, "/api/me/devices", E2EDevices.Any());
            var mailboxId = (await TestJson.Get(rig.Admin, $"/api/documents/{personalId}/children"))
                .GetProperty("children").EnumerateArray()
                .Single(c => c.GetProperty("name").GetString() == "My Mailbox").GetProperty("id").GetGuid();
            var notebookId = (await TestJson.Post(rig.Admin, $"/api/documents/{mailboxId}/children",
                new { name = $"NB {Guid.NewGuid():N}"[..12], folderMask = "notes" })).GetProperty("id").GetGuid();

            var proposedDoc = Guid.CreateVersion7();
            var proposedVersion = Guid.CreateVersion7();
            var uuid = Guid.NewGuid().ToString();
            var now = DateTimeOffset.UtcNow;
            var message = new MimeMessage
            {
                Subject = "Offline note",
                Date = now,
                Body = new TextPart(TextFormat.Plain) { Text = "written on the road" },
            };
            message.Headers.Add("X-Universally-Unique-Identifier", uuid);
            using var buffer = new MemoryStream();
            message.WriteTo(buffer);
            var bytes = buffer.ToArray();
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var entries = new List<SyncJournalEntry>
            {
                SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewDocument,
                    new SyncJournalTarget(DocumentId: proposedDoc, ParentId: notebookId, VersionId: proposedVersion), null,
                    new NewDocumentPayload("Offline note", FileExtension: ".eml", Sha256: sha, Note: true, NoteUuid: uuid), authoredAt: now),
            };
            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var (state, _) = await sync.CreateOrResumeAsync(batch, [new OfflineSyncBlobDeclaration(sha, bytes.Length, "message/rfc822")]);
            var uploaded = await sync.UploadMissingBlobsAsync(state, (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)));
            var applied = await sync.ApplyAsync(uploaded);

            Assert.Equal("completed", applied.Status);
            Assert.Equal(1, applied.AppliedCount);
            Assert.Equal(0, applied.RefusedCount);
            var row = applied.Entries.Single();
            Assert.Equal(proposedDoc, row.DocumentId);
            Assert.Equal(proposedVersion, row.ServerEntityId);

            var document = await TestJson.Get(rig.Admin, $"/api/documents/{proposedDoc}");
            Assert.Equal("Offline note", document.GetProperty("name").GetString());
            Assert.Equal("Note", (await TestJson.Get(rig.Admin, $"/api/documents/{proposedDoc}/mask")).GetProperty("name").GetString());
            var fields = (await TestJson.Get(rig.Admin, $"/api/documents/{proposedDoc}/index-data")).GetProperty("fields").EnumerateArray().ToList();
            Assert.Contains(fields, f => f.GetProperty("fieldName").GetString() == "Note UUID" && f.GetProperty("values")[0].GetString() == uuid);
            Assert.Contains(fields, f => f.GetProperty("fieldName").GetString() == "Modified");
            Assert.Contains(await ChildrenAsync(rig, notebookId), c => c.GetProperty("id").GetGuid() == proposedDoc);
            var versions = await VersionsAsync(rig, proposedDoc);
            var version = Assert.Single(versions);
            Assert.Equal(sha, version.GetProperty("sha256Hash").GetString());
            Assert.Equal(".eml", version.GetProperty("fileExtension").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Typed_folders_and_typed_contacts_created_offline_apply_their_fields_and_card()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            await _factory.GrantTenantAdminAsync(rig.AdminEmail);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));

            var mask = await TestJson.Post(rig.Admin, "/api/masks", new
            {
                name = $"Case {Guid.NewGuid():N}"[..24],
                fields = new object[] { new { name = "Case number", dataType = 0, isRequired = true, isList = false } },
            });
            var maskId = mask.GetProperty("id").GetGuid();
            using (var scope = _factory.Services.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = rig.TenantId;
                var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
                // The API creates tenant masks as item masks; a folder mask with a required field is what a typed
                // folder create has to carry offline.
                (await db.Masks.SingleAsync(m => m.Id == maskId)).IsFolderMask = true;
                await db.SaveChangesAsync();
            }

            var maskVersionId = await CurrentMaskVersionIdAsync(rig.TenantId, maskId);
            var fieldId = mask.GetProperty("fields")[0].GetProperty("id").GetGuid();

            var proposedFolder = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            var folderEntries = new List<SyncJournalEntry>
            {
                SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewFolder,
                    new SyncJournalTarget(DocumentId: proposedFolder, ParentId: rig.RepoId), null,
                    new NewFolderPayload("Typed offline folder", maskVersionId, [new OfflineFieldValue(fieldId, ["C-7"])]),
                    authoredAt: now),
            };
            var folderBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), folderEntries);
            var (folderState, _) = await sync.CreateOrResumeAsync(folderBatch, []);
            var folderApplied = await sync.ApplyAsync(folderState);
            Assert.Equal(1, folderApplied.AppliedCount);
            Assert.Equal(0, folderApplied.RefusedCount);
            Assert.Equal("completed", folderApplied.Status);
            Assert.Equal(proposedFolder, folderApplied.Entries.Single().DocumentId);
            var stored = (await TestJson.Get(rig.Admin, $"/api/documents/{proposedFolder}/index-data")).GetProperty("fields")
                .EnumerateArray().Single(f => f.GetProperty("fieldDefinitionId").GetGuid() == fieldId);
            Assert.Equal(["C-7"], stored.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
            Assert.Equal(maskId, (await TestJson.Get(rig.Admin, $"/api/documents/{proposedFolder}/mask")).GetProperty("maskId").GetGuid());

            var personalId = (await TestJson.Post(rig.Admin, "/api/me/personal-repository", new { })).GetProperty("id").GetGuid();
            var addressbookId = (await TestJson.Get(rig.Admin, $"/api/documents/{personalId}/children"))
                .GetProperty("children").EnumerateArray()
                .Single(c => c.GetProperty("name").GetString() == "My Addressbook").GetProperty("id").GetGuid();
            var proposedContact = Guid.CreateVersion7();
            const string card = """{"givenName":"Ada","familyName":"Lovelace","note":"written on the road","emails":[{"value":"ada@example.org","type":"work"}]}""";
            var contactEntries = new List<SyncJournalEntry>
            {
                SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewDocument,
                    new SyncJournalTarget(DocumentId: proposedContact, ParentId: addressbookId), null,
                    new NewDocumentPayload("Ada Lovelace", TypedCardKind: "contact", TypedCardJson: card), authoredAt: now.AddSeconds(1)),
            };
            var contactBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), contactEntries);
            var (contactState, _) = await sync.CreateOrResumeAsync(contactBatch, []);
            var contactApplied = await sync.ApplyAsync(contactState);
            Assert.Equal("completed", contactApplied.Status);
            Assert.Equal(1, contactApplied.AppliedCount);
            Assert.Equal(0, contactApplied.RefusedCount);
            Assert.Equal(proposedContact, contactApplied.Entries.Single().DocumentId);
            var contact = await TestJson.Get(rig.Admin, $"/api/documents/{proposedContact}");
            Assert.Equal("Ada Lovelace", contact.GetProperty("name").GetString());
            Assert.Equal("Contact", (await TestJson.Get(rig.Admin, $"/api/documents/{proposedContact}/mask")).GetProperty("name").GetString());
            var contactCard = await TestJson.Get(rig.Admin, $"/api/documents/{proposedContact}/contact-card");
            Assert.Equal("Lovelace", contactCard.GetProperty("familyName").GetString());
            Assert.Equal("written on the road", contactCard.GetProperty("note").GetString());
            Assert.Equal("ada@example.org", contactCard.GetProperty("emails")[0].GetProperty("value").GetString());
            var versions = await VersionsAsync(rig, proposedContact);
            Assert.Equal(".vcf", Assert.Single(versions).GetProperty("fileExtension").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Duplicate_content_and_new_version_base_conflicts_are_item_wise_and_re_evaluate()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));

            var duplicateBytes = Encoding.UTF8.GetBytes("duplicate content for the candidate");
            var duplicateSha = Convert.ToHexStringLower(SHA256.HashData(duplicateBytes));
            var candidateId = await CreateDocumentAsync(rig, "Duplicate candidate", Encoding.UTF8.GetString(duplicateBytes));
            var dupTarget = await CreateDocumentAsync(rig, "Dup target", "dup target base");
            var dupTargetVersionId = await CurrentVersionAsync(rig, dupTarget);
            var dupTargetVersion = await VersionAsync(rig, dupTarget, dupTargetVersionId);
            var baseTarget = await CreateDocumentAsync(rig, "Base target", "base target v1");
            var baseTargetVersionId = await CurrentVersionAsync(rig, baseTarget);
            var baseTargetVersion = await VersionAsync(rig, baseTarget, baseTargetVersionId);
            var serverNewer = await AddVersionAsync(rig, baseTarget, "server newer version");
            var serverNewerId = serverNewer.GetProperty("id").GetGuid();
            var serverNewerSha = serverNewer.GetProperty("sha256Hash").GetString();
            var uniqueBytes = Encoding.UTF8.GetBytes("offline unique new version");
            var uniqueSha = Convert.ToHexStringLower(SHA256.HashData(uniqueBytes));
            var proposedDupDoc = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;

            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: dupTarget, VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(VersionId: dupTargetVersionId, Sha256: dupTargetVersion.GetProperty("sha256Hash").GetString()),
                new NewVersionPayload(duplicateSha, ".txt"), authoredAt: now));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: baseTarget, VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(VersionId: baseTargetVersionId, Sha256: baseTargetVersion.GetProperty("sha256Hash").GetString()),
                new NewVersionPayload(uniqueSha, ".txt"), authoredAt: now.AddSeconds(1)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: proposedDupDoc, ParentId: rig.RepoId), null,
                new NewDocumentPayload("Duplicate doc", FileExtension: ".txt", Sha256: duplicateSha), authoredAt: now.AddSeconds(2)));

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var declarations = new[]
            {
                new OfflineSyncBlobDeclaration(duplicateSha, duplicateBytes.Length, "text/plain"),
                new OfflineSyncBlobDeclaration(uniqueSha, uniqueBytes.Length, "text/plain"),
            };
            var (state, _) = await sync.CreateOrResumeAsync(batch, declarations);
            var uploaded = await sync.UploadMissingBlobsAsync(state, (b, _) => Task.FromResult<Stream?>(
                new MemoryStream(b.Sha256 == duplicateSha ? duplicateBytes : uniqueBytes)));
            var first = await sync.ApplyAsync(uploaded);

            Assert.Equal("active", first.Status);
            Assert.Equal(0, first.AppliedCount);
            Assert.Equal(3, first.ConflictedCount);
            var duplicateVersion = first.Entries.Single(e => e.Sequence == 1);
            Assert.Equal("content", duplicateVersion.Conflict!.Kind);
            Assert.Contains(duplicateVersion.Conflict.Duplicates!, d => d.Id == candidateId && d.Name.StartsWith("Duplicate candidate", StringComparison.Ordinal));
            var baseConflict = first.Entries.Single(e => e.Sequence == 2);
            Assert.Equal("version", baseConflict.Conflict!.Kind);
            Assert.Equal(serverNewerId, baseConflict.Conflict.VersionId);
            Assert.Equal(2, baseConflict.Conflict.VersionNumber);
            Assert.Equal(serverNewerSha, baseConflict.Conflict.Sha256, ignoreCase: true);
            var duplicateDoc = first.Entries.Single(e => e.Sequence == 3);
            Assert.Equal("content", duplicateDoc.Conflict!.Kind);
            Assert.Contains(duplicateDoc.Conflict.Duplicates!, d => d.Id == candidateId);
            Assert.DoesNotContain(await ChildrenAsync(rig, rig.RepoId), d => d.GetProperty("id").GetGuid() == proposedDupDoc);
            Assert.Single(await VersionsAsync(rig, dupTarget));
            Assert.Equal(2, (await VersionsAsync(rig, baseTarget)).Count);

            // Make the server's base version current again; re-applying re-evaluates the base conflict cleanly.
            using (var restore = new HttpRequestMessage(HttpMethod.Post, $"/api/documents/{baseTarget}/versions/{baseTargetVersionId}/restore"))
            {
                restore.Headers.TryAddWithoutValidation("If-Match", await DocumentEtagAsync(rig, baseTarget));
                (await rig.Admin.SendAsync(restore)).EnsureSuccessStatusCode();
            }

            var second = await sync.ApplyAsync(first);
            Assert.Equal(1, second.AppliedCount);
            Assert.Equal(2, second.ConflictedCount);
            Assert.Equal("applied", second.Entries.Single(e => e.Sequence == 2).Status);
            Assert.Equal("conflicted", second.Entries.Single(e => e.Sequence == 1).Status);
            Assert.Equal("conflicted", second.Entries.Single(e => e.Sequence == 3).Status);
            var baseVersions = await VersionsAsync(rig, baseTarget);
            Assert.Equal(3, baseVersions.Count);
            Assert.Contains(baseVersions, v => v.GetProperty("sha256Hash").GetString() == uniqueSha);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Moves_and_renames_apply_with_base_etags_and_conflict_on_server_changes()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            var sync = new OfflineSyncClient(ApiCore.Over(rig.Admin));

            var folderId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Move target {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            var moveOk = await CreateDocumentAsync(rig, "Move ok", "move-ok");
            var renameOk = await CreateDocumentAsync(rig, "Rename ok", "rename-ok");
            var renameConflict = await CreateDocumentAsync(rig, "Rename conflict", "rename-conflict");
            var moveConflict = await CreateDocumentAsync(rig, "Move conflict", "move-conflict");
            var moveOkEtag = await DocumentEtagAsync(rig, moveOk);
            var renameOkEtag = await DocumentEtagAsync(rig, renameOk);
            var renameConflictEtag = await DocumentEtagAsync(rig, renameConflict);
            var moveConflictEtag = await DocumentEtagAsync(rig, moveConflict);

            using (var rename = await PutWithTagAsync(rig.Admin, $"/api/documents/{renameConflict}",
                new { name = "Server renamed" }, await DocumentEtagAsync(rig, renameConflict)))
            {
                rename.EnsureSuccessStatusCode();
            }

            await TestJson.Put(rig.Admin, $"/api/documents/{moveConflict}/tags", new { tags = new[] { "server-tag" } });
            var now = DateTimeOffset.UtcNow;
            var entries = new List<SyncJournalEntry>();
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.Move,
                new SyncJournalTarget(DocumentId: moveOk), new SyncJournalBase(DocumentEtag: moveOkEtag),
                new MovePayload(folderId), authoredAt: now));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.Rename,
                new SyncJournalTarget(DocumentId: renameOk), new SyncJournalBase(DocumentEtag: renameOkEtag),
                new RenamePayload("Offline renamed"), authoredAt: now.AddSeconds(1)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.Rename,
                new SyncJournalTarget(DocumentId: renameConflict), new SyncJournalBase(DocumentEtag: renameConflictEtag),
                new RenamePayload("Offline rename"), authoredAt: now.AddSeconds(2)));
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.Move,
                new SyncJournalTarget(DocumentId: moveConflict), new SyncJournalBase(DocumentEtag: moveConflictEtag),
                new MovePayload(folderId), authoredAt: now.AddSeconds(3)));

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), entries);
            var (state, _) = await sync.CreateOrResumeAsync(batch);
            var applied = await sync.ApplyAsync(state);

            Assert.Equal("active", applied.Status);
            Assert.Equal(2, applied.AppliedCount);
            Assert.Equal(2, applied.ConflictedCount);
            Assert.Contains(await ChildrenAsync(rig, folderId), d => d.GetProperty("id").GetGuid() == moveOk);
            Assert.Equal("Offline renamed", (await TestJson.Get(rig.Admin, $"/api/documents/{renameOk}")).GetProperty("name").GetString());

            var renameConflictEntry = applied.Entries.Single(e => e.Sequence == 3);
            Assert.Equal("document", renameConflictEntry.Conflict!.Kind);
            Assert.Equal("Server renamed", renameConflictEntry.Conflict.Name);
            Assert.True(renameConflictEntry.Conflict.Present);
            Assert.NotEqual(renameConflictEtag, renameConflictEntry.Conflict.DocumentEtag);
            var moveConflictEntry = applied.Entries.Single(e => e.Sequence == 4);
            Assert.Equal("document", moveConflictEntry.Conflict!.Kind);
            Assert.True(moveConflictEntry.Conflict.Present);
            Assert.NotEqual(moveConflictEtag, moveConflictEntry.Conflict.DocumentEtag);
            Assert.DoesNotContain(await ChildrenAsync(rig, folderId), d => d.GetProperty("id").GetGuid() == moveConflict);
            Assert.Contains("server-tag", (await TestJson.Get(rig.Admin, $"/api/documents/{moveConflict}/tags"))
                .GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    private static async Task<List<JsonElement>> ChildrenAsync(Rig rig, Guid parentId)
    {
        var json = await TestJson.Get(rig.Admin, $"/api/documents/{parentId}/children");
        return json.GetProperty("children").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static async Task<List<JsonElement>> VersionsAsync(Rig rig, Guid documentId)
    {
        var json = await TestJson.Get(rig.Admin, $"/api/documents/{documentId}/versions");
        return json.GetProperty("versions").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static async Task<JsonElement> VersionAsync(Rig rig, Guid documentId, Guid versionId)
    {
        var versions = await VersionsAsync(rig, documentId);
        return versions.Single(v => v.GetProperty("id").GetGuid() == versionId);
    }

    private static async Task<JsonElement> AddVersionAsync(Rig rig, Guid documentId, string content, string fileExtension = ".txt")
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var created = await TestJson.Post(rig.Admin, $"/api/documents/{documentId}/versions", new { fileExtension });
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
        }

        return await TestJson.Put(rig.Admin, $"/api/documents/{documentId}/versions/{created.GetProperty("id").GetGuid()}",
            new { allowDuplicate = true });
    }
}
