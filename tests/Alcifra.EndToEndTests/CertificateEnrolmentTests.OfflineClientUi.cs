using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.EndToEndTests;

// Offline write-back desktop UI foundation (ADR 1230): the shared edit session records edits against a real
// offline export, the shared sync session signs/uploads/applies them, and the working store's base advances.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task Offline_edit_session_and_sync_session_round_trip_a_real_export()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            await EnrollReaderCertificateAsync(rig);
            var adminId = (await TestJson.Get(rig.Admin, "/api/me")).GetProperty("userId").GetGuid();
            await TestJson.Put(rig.Owner, $"/api/documents/{rig.RepoId}/acl-entries/users/{adminId}", new
            {
                canSee = true,
                canReadContent = true,
                canEditContent = true,
                canEditIndexData = true,
                canAnnotate = true,
                canDelete = true,
                canMove = true,
                canCreateSubItems = true,
                canCreateChildren = true,
            });

            var docId = await CreateDocumentAsync(rig, "Road document", "base content");
            var versionId = await CurrentVersionAsync(rig, docId);
            var docLinks = await TestJson.Get(rig.Admin, $"/api/documents/{rig.RepoId}");
            var exportHref = docLinks.GetProperty("links").EnumerateArray()
                .Single(l => l.GetProperty("rel").GetString() == "offlineExport").GetProperty("href").GetString()!;
            using var exportResponse = await rig.Admin.GetAsync(exportHref);
            exportResponse.EnsureSuccessStatusCode();
            var exportBytes = await exportResponse.Content.ReadAsByteArrayAsync();

            var directory = Directory.CreateTempSubdirectory("offline-client-ui-").FullName;
            try
            {
                var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(exportBytes), directory, "Road copy");
                var author = new OfflineSnapshotAuthor(adminId, "Enrolment Admin");
                var editor = await OfflineEditSession.OpenAsync(store, author);

                var folder = (await editor.CreateFolderAsync(rig.RepoId, "New road folder")).Changed.Single();
                var newFolderId = folder.Target.DocumentId!.Value;
                // A PDF original: the annotation below applies only where native (ADR 1268).
                var created = (await editor.CreateDocumentAsync(newFolderId, "Road note.pdf",
                    Encoding.UTF8.GetBytes("written on the road"), ".pdf")).Changed.Single();
                var newDocId = created.Target.DocumentId!.Value;
                var newVersionId = created.Target.VersionId!.Value;
                await editor.AddAnnotationAsync(newDocId, newVersionId,
                    new AnnotationPayload(0, 0, 0.2, 0.3, 0.2, 0.1, null, "Road annotation", "#FFEB3B"));
                await editor.AddChatMessageAsync(newDocId, "Road chat");
                await editor.SetTagsAsync(docId, ["road-tag"]);
                await editor.RenameAsync(docId, "Road document renamed");
                await editor.AddAnnotationAsync(docId, versionId,
                    new AnnotationPayload(0, 0, 0.4, 0.5, null, null, null, "Note on base", "#FFEB3B"));

                var coordinator = OfflineSyncSession.Open(store, author);
                var changes = await coordinator.ListChangesAsync();
                Assert.Equal(7, changes.Rows.Count);
                Assert.Contains(changes.Rows, r => r.Entry.Operation == SyncOperationKind.Rename && r.NewValue == "Road document renamed" && r.OldValue is { Length: > 0 });
                var result = await coordinator.SyncAsync(signingKey, [.. changes.Rows.Select(r => r.Entry.IdempotencyKey)],
                    ApiCore.Over(rig.Admin));
                Assert.True(result.Conflicted == 0, string.Join("; ", result.Rows.Where(r => r.State == "conflicted").Select(r => $"{r.Entry.Operation}:{r.ErrorCode}:{r.Conflict?.Kind}")));
                Assert.Equal(0, result.Refused);
                Assert.Equal(7, result.Applied);
                Assert.Empty((await store.ReadJournalAsync()));

                // Server state has every change.
                var children = await TestJson.Get(rig.Admin, $"/api/documents/{newFolderId}/children");
                Assert.Contains(children.GetProperty("children").EnumerateArray(), c => c.GetProperty("id").GetGuid() == newDocId);
                var createdVersions = await VersionsAsync(rig, newDocId);
                Assert.Single(createdVersions);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("written on the road"))),
                    createdVersions[0].GetProperty("sha256Hash").GetString());
                var renamed = await TestJson.Get(rig.Admin, $"/api/documents/{docId}");
                Assert.Equal("Road document renamed", renamed.GetProperty("name").GetString());
                var tags = await TestJson.Get(rig.Admin, $"/api/documents/{docId}/tags");
                Assert.Contains("road-tag", tags.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
                var notes = await TestJson.Get(rig.Admin, $"/api/documents/{newDocId}/versions/{newVersionId}/annotations");
                Assert.Contains(notes.GetProperty("annotations").EnumerateArray(), a => a.GetProperty("text").GetString() == "Road annotation");
                var chat = await TestJson.Get(rig.Admin, $"/api/documents/{newDocId}/chat");
                Assert.Contains(chat.GetProperty("messages").EnumerateArray(), m => m.GetProperty("body").GetString() == "Road chat");

                // The working store's base advanced: the new folder is in the base snapshot and the journal is empty.
                var baseDocs = Encoding.UTF8.GetString((await store.Base.ReadAsync("tree/documents.jsonl"))!);
                Assert.Contains(newFolderId.ToString(), baseDocs, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("New road folder", baseDocs, StringComparison.Ordinal);

                // The synced new item is editable again against the advanced base (its capability row was inherited).
                var afterSync = await OfflineEditSession.OpenAsync(store, author);
                await afterSync.RenameAsync(newDocId, "Road note renamed after sync");
                var afterChanges = await OfflineSyncSession.Open(store, author).ListChangesAsync();
                Assert.Contains(afterChanges.Rows, r => r.Entry.Operation == SyncOperationKind.Rename
                    && r.Entry.Target.DocumentId == newDocId && r.NewValue == "Road note renamed after sync");
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }
    [Fact]
    public async Task Offline_conflict_is_resolved_and_synced_again_through_the_shared_coordinator()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            await EnrollReaderCertificateAsync(rig);
            var adminId = (await TestJson.Get(rig.Admin, "/api/me")).GetProperty("userId").GetGuid();
            await TestJson.Put(rig.Owner, $"/api/documents/{rig.RepoId}/acl-entries/users/{adminId}", new
            {
                canSee = true,
                canReadContent = true,
                canEditContent = true,
                canEditIndexData = true,
                canAnnotate = true,
                canDelete = true,
                canMove = true,
                canCreateSubItems = true,
                canCreateChildren = true,
            });

            var docId = await CreateDocumentAsync(rig, "Conflict road", "conflict content");
            var links = await TestJson.Get(rig.Admin, $"/api/documents/{rig.RepoId}");
            var exportHref = links.GetProperty("links").EnumerateArray()
                .Single(l => l.GetProperty("rel").GetString() == "offlineExport").GetProperty("href").GetString()!;
            using var exportResponse = await rig.Admin.GetAsync(exportHref);
            exportResponse.EnsureSuccessStatusCode();
            var exportBytes = await exportResponse.Content.ReadAsByteArrayAsync();

            var directory = Directory.CreateTempSubdirectory("offline-conflict-ui-").FullName;
            try
            {
                var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(exportBytes), directory, "Road copy");
                var author = new OfflineSnapshotAuthor(adminId, "Enrolment Admin");
                var editor = await OfflineEditSession.OpenAsync(store, author);
                await editor.RenameAsync(docId, "Offline rename");

                var etag = await DocumentEtagAsync(rig, docId);
                using (var serverRename = await PutWithTagAsync(rig.Admin, $"/api/documents/{docId}", new { name = "Server rename" }, etag))
                {
                    serverRename.EnsureSuccessStatusCode();
                }

                var coordinator = OfflineSyncSession.Open(store, author);
                var first = await coordinator.SyncAsync(signingKey, [.. (await coordinator.ListChangesAsync()).Rows.Select(r => r.Entry.IdempotencyKey)],
                    ApiCore.Over(rig.Admin));
                Assert.Equal(1, first.Conflicted);
                var conflictRow = Assert.Single(first.Rows, r => r.State == "conflicted");
                Assert.NotNull(conflictRow.Conflict);
                Assert.Equal("document", conflictRow.Conflict!.Kind);
                Assert.Equal("Server rename", conflictRow.Conflict.Name);

                var afterKeepLocal = await coordinator.KeepLocalAsync(conflictRow.Entry.IdempotencyKey, conflictRow.Conflict);
                var pending = Assert.Single(afterKeepLocal.Rows);
                Assert.Equal("pending", pending.State);

                var second = await coordinator.SyncAsync(signingKey, [pending.Entry.IdempotencyKey], ApiCore.Over(rig.Admin));
                Assert.Equal(1, second.Applied);
                Assert.Equal(0, second.Conflicted);
                Assert.Equal("Offline rename", (await TestJson.Get(rig.Admin, $"/api/documents/{docId}")).GetProperty("name").GetString());
                Assert.Empty(await store.ReadJournalAsync());
                Assert.Contains("Offline rename", Encoding.UTF8.GetString((await store.Base.ReadAsync("tree/documents.jsonl"))!), StringComparison.Ordinal);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Offline_edit_on_a_sealed_document_seals_the_content_to_the_server_audience_at_sync()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            await EnrollReaderCertificateAsync(rig);
            var adminId = (await TestJson.Get(rig.Admin, "/api/me")).GetProperty("userId").GetGuid();
            await TestJson.Put(rig.Owner, $"/api/documents/{rig.RepoId}/acl-entries/users/{adminId}", new
            {
                canSee = true,
                canReadContent = true,
                canEditContent = true,
                canEditIndexData = true,
                canAnnotate = true,
                canDelete = true,
                canMove = true,
                canCreateSubItems = true,
                canCreateChildren = true,
            });
            var core = ApiCore.Over(rig.Admin);
            var sealedDocId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Sealed road {Guid.NewGuid():N}", maskId = SealedDocument.MaskId })).GetProperty("id").GetGuid();
            var audience = await new OfflineSealAudienceClient(core).GetForDocumentAsync(sealedDocId);
            var initialEnvelope = audience.Seal(Encoding.UTF8.GetBytes("sealed initial"), "text/plain", "initial.txt");
            var initialSha = Convert.ToHexStringLower(SHA256.HashData(initialEnvelope));
            var initialEntry = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: sealedDocId, VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(), new NewVersionPayload(initialSha, SealedDocument.FileExtension), authoredAt: DateTimeOffset.UtcNow);
            var initialBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), [initialEntry]);
            var sync = new OfflineSyncClient(core);
            var (state, _) = await sync.CreateOrResumeAsync(initialBatch,
                [new OfflineSyncBlobDeclaration(initialSha, initialEnvelope.Length, "application/pkcs7-mime")]);
            var uploaded = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(initialEnvelope)));
            Assert.Equal("completed", (await sync.ApplyAsync(uploaded)).Status);

            var docLinks = await TestJson.Get(rig.Admin, $"/api/documents/{rig.RepoId}");
            var exportHref = docLinks.GetProperty("links").EnumerateArray()
                .Single(l => l.GetProperty("rel").GetString() == "offlineExport").GetProperty("href").GetString()!;
            using var exportResponse = await rig.Admin.GetAsync(exportHref);
            exportResponse.EnsureSuccessStatusCode();
            var exportBytes = await exportResponse.Content.ReadAsByteArrayAsync();

            var directory = Directory.CreateTempSubdirectory("offline-sealed-ui-").FullName;
            try
            {
                var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(exportBytes), directory, "Sealed road copy");
                var author = new OfflineSnapshotAuthor(adminId, "Enrolment Admin");
                var editor = await OfflineEditSession.OpenAsync(store, author);
                await editor.CreateVersionAsync(sealedDocId, Encoding.UTF8.GetBytes("v2 sealed plaintext"), ".txt", "sealed v2");
                var coordinator = OfflineSyncSession.Open(store, author);
                var pending = await coordinator.ListChangesAsync();
                var result = await coordinator.SyncAsync(signingKey, [pending.Rows[0].Entry.IdempotencyKey], core);
                Assert.Equal(1, result.Applied);
                Assert.Equal(0, result.Refused);
                Assert.Equal(0, result.Conflicted);

                var versions = await VersionsAsync(rig, sealedDocId);
                Assert.Equal(2, versions.Count);
                var latest = versions[0];
                Assert.Equal(SealedDocument.FileExtension, latest.GetProperty("fileExtension").GetString());
                Assert.NotEqual(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("v2 sealed plaintext"))),
                    latest.GetProperty("sha256Hash").GetString());
                Assert.Empty(await store.ReadJournalAsync());
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

}
