using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.OfflineSync;
using Alcifra.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Alcifra.EndToEndTests;

// Offline write-back slice 6 (ADR 1230): user-scoped staged pending sync between devices — stage, resume, list,
// download, confirm opaque sealed blobs, discard, owner-only visibility and expiry sweep.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task Pending_sync_batch_stages_lists_downloads_and_discards_for_owner_only()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var pending = new OfflinePendingSyncClient(ApiCore.Over(rig.Admin));
            var member = new OfflinePendingSyncClient(ApiCore.Over(rig.Member));
            var adminId = (await TestJson.Get(rig.Admin, "/api/me")).GetProperty("userId").GetGuid();

            var bytes = Encoding.UTF8.GetBytes("pending content");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var proposedDoc = Guid.CreateVersion7();
            var proposedVersion = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            var journal = new List<SyncJournalEntry>();
            journal.Add(SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: proposedDoc, ParentId: rig.RepoId, VersionId: proposedVersion), null,
                new NewDocumentPayload("Staged document", Sha256: sha, FileExtension: ".txt"), authoredAt: now));
            journal.Add(SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: proposedDoc),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "staged-tag")),
                new TagPayload("staged-tag"), dependencies: [1], authoredAt: now.AddSeconds(1)));
            var fragment = OfflinePendingSyncClient.BuildFragment(journal, [journal[1].IdempotencyKey]);
            Assert.Equal(2, fragment.Count);
            Assert.False(fragment[0].Unresolved);
            Assert.True(fragment[1].Unresolved);

            var batchId = Guid.CreateVersion7();
            var journalId = Guid.NewGuid();
            var deviceId = Guid.NewGuid();
            var (createdState, created) = await pending.CreateOrResumeAsync(
                batchId, journalId, deviceId, "Phone",
                fragment, [new OfflinePendingBlobDeclaration(sha, bytes.Length, "text/plain")]);
            Assert.True(created);
            Assert.Equal(batchId, createdState.BatchId);
            Assert.Equal("Phone", createdState.DeviceName);
            Assert.Equal(2, createdState.Entries.Count);
            var blob = Assert.Single(createdState.Blobs);
            Assert.Null(blob.UploadedAt);
            Assert.NotNull(blob.UploadUrl);
            Assert.NotNull(blob.ConfirmHref);
            Assert.Null(blob.DownloadUrl);

            // Another user in the same tenant cannot list, read or discard it; a service account is refused outright.
            Assert.DoesNotContain(await member.ListAsync(), b => b.BatchId == batchId);
            await ExpectRefusalAsync(await rig.Member.GetAsync(createdState.SelfHref),
                HttpStatusCode.NotFound, "OFFLINE_PENDING_BATCH_NOT_FOUND");
            await ExpectRefusalAsync(await rig.Member.DeleteAsync(createdState.SelfHref),
                HttpStatusCode.NotFound, "OFFLINE_PENDING_BATCH_NOT_FOUND");
            await ExpectRefusalAsync(await rig.Owner.GetAsync("/api/offline-sync/pending-batches"),
                HttpStatusCode.Forbidden, "OFFLINE_PENDING_USER_REQUIRED");

            var uploaded = await pending.UploadMissingBlobsAsync(createdState,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)));
            var uploadedBlob = Assert.Single(uploaded.Blobs);
            Assert.NotNull(uploadedBlob.UploadedAt);
            Assert.NotNull(uploadedBlob.DownloadUrl);
            Assert.Null(uploadedBlob.UploadUrl);
            Assert.Equal(bytes, await pending.DownloadBlobAsync(uploadedBlob));

            var listed = Assert.Single(await pending.ListAsync(), b => b.BatchId == batchId);
            Assert.Equal(createdState.SelfHref, listed.SelfHref);
            Assert.Equal(2, listed.EntryCount);
            Assert.Equal(1, listed.UnresolvedCount);
            Assert.Equal(1, listed.BlobCount);
            Assert.Equal("Phone", listed.DeviceName);

            var (resumed, createdAgain) = await pending.CreateOrResumeAsync(
                batchId, journalId, deviceId, "Phone",
                fragment, [new OfflinePendingBlobDeclaration(sha, bytes.Length, "text/plain")]);
            Assert.False(createdAgain);
            Assert.Equal(createdState.EntriesHash, resumed.EntriesHash);

            var root = Links(await TestJson.Get(rig.Admin, "/api"));
            var conflicting = new
            {
                batchId,
                journalId = Guid.NewGuid(),
                deviceId,
                deviceName = "Phone",
                entries = fragment.Select(e => new { entry = e.Entry, unresolved = e.Unresolved }).ToList(),
                blobs = new[] { new Dictionary<string, object?> { ["sha256"] = sha, ["sizeBytes"] = bytes.Length, ["contentType"] = "text/plain", ["sealed"] = false } },
            };
            using (var conflict = await rig.Admin.PostAsJsonAsync(root["offlinePendingBatches"], conflicting))
            {
                await ExpectRefusalAsync(conflict, HttpStatusCode.Conflict, "OFFLINE_PENDING_BATCH_CONFLICT");
            }

            await pending.DiscardAsync(uploaded);
            Assert.DoesNotContain(await pending.ListAsync(), b => b.BatchId == batchId);
            await ExpectRefusalAsync(await rig.Admin.GetAsync(uploaded.SelfHref),
                HttpStatusCode.NotFound, "OFFLINE_PENDING_BATCH_NOT_FOUND");
            var key = OfflinePendingBatchObjects.Key(rig.TenantId, adminId, batchId, sha);
            using (var scope = _factory.Services.CreateScope())
            {
                Assert.False(await scope.ServiceProvider.GetRequiredService<IObjectStorageClient>().ExistsAsync(key));
                var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
                Assert.False(await db.OfflinePendingBatches.IgnoreQueryFilters().AnyAsync(b => b.BatchId == batchId));
                Assert.False(await db.OfflinePendingBlobs.IgnoreQueryFilters().AnyAsync(b => b.PendingBatchRowId != Guid.Empty && b.Sha256 == sha && b.TenantId == rig.TenantId));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Pending_blob_confirm_verifies_plaintext_and_accepts_opaque_sealed_envelope()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var pending = new OfflinePendingSyncClient(ApiCore.Over(rig.Admin));
            var adminId = (await TestJson.Get(rig.Admin, "/api/me")).GetProperty("userId").GetGuid();
            var plainBytes = Encoding.UTF8.GetBytes("plain payload");
            var plainSha = Convert.ToHexStringLower(SHA256.HashData(plainBytes));
            var sealedPlainSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("sealed plaintext")));
            var envelope = Encoding.UTF8.GetBytes("OPAQUE-CMS-ENVELOPE-BYTES");

            var journal = new List<SyncJournalEntry>();
            journal.Add(SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: Guid.CreateVersion7(), ParentId: rig.RepoId), null,
                new NewDocumentPayload("Plain payload", Sha256: plainSha, FileExtension: ".txt")));
            var batchId = Guid.CreateVersion7();
            var (state, _) = await pending.CreateOrResumeAsync(
                batchId, Guid.NewGuid(), Guid.NewGuid(), "Phone",
                [new OfflinePendingEntryDeclaration(journal[0], Unresolved: true)],
                [
                    new OfflinePendingBlobDeclaration(plainSha, plainBytes.Length, "text/plain"),
                    new OfflinePendingBlobDeclaration(sealedPlainSha, envelope.Length, "application/pkcs7-mime", Sealed: true),
                ]);

            var plainBlob = state.Blobs.Single(b => b.Sha256 == plainSha);
            using (var storage = new HttpClient())
            {
                (await storage.PutAsync(plainBlob.UploadUrl!, new ByteArrayContent(Encoding.UTF8.GetBytes("WRONG payload")))).EnsureSuccessStatusCode();
            }

            await ExpectRefusalAsync(await rig.Admin.PutAsync(plainBlob.ConfirmHref!, null),
                HttpStatusCode.BadRequest, "OFFLINE_SYNC_BLOB_MISMATCH");
            var plainKey = OfflinePendingBatchObjects.Key(rig.TenantId, adminId, batchId, plainSha);
            using (var scope = _factory.Services.CreateScope())
            {
                Assert.False(await scope.ServiceProvider.GetRequiredService<IObjectStorageClient>().ExistsAsync(plainKey));
            }

            using (var storage = new HttpClient())
            {
                (await storage.PutAsync(plainBlob.UploadUrl!, new ByteArrayContent(plainBytes))).EnsureSuccessStatusCode();
            }

            var uploadedPlain = await pending.ConfirmBlobAsync(plainBlob);
            Assert.NotNull(uploadedPlain.Blobs.Single(b => b.Sha256 == plainSha).UploadedAt);

            // A sealed blob's stored bytes are opaque: size is enforced, but they need not hash to the plaintext SHA.
            var sealedBlob = uploadedPlain.Blobs.Single(b => b.Sha256 == sealedPlainSha);
            using (var storage = new HttpClient())
            {
                (await storage.PutAsync(sealedBlob.UploadUrl!, new ByteArrayContent(envelope[..5]))).EnsureSuccessStatusCode();
            }

            await ExpectRefusalAsync(await rig.Admin.PutAsync(sealedBlob.ConfirmHref!, null),
                HttpStatusCode.BadRequest, "OFFLINE_SYNC_BLOB_MISMATCH");
            using (var storage = new HttpClient())
            {
                (await storage.PutAsync(sealedBlob.UploadUrl!, new ByteArrayContent(envelope))).EnsureSuccessStatusCode();
            }

            var confirmed = await pending.ConfirmBlobAsync(sealedBlob);
            var confirmedSealed = confirmed.Blobs.Single(b => b.Sha256 == sealedPlainSha);
            Assert.NotNull(confirmedSealed.UploadedAt);
            Assert.Equal(envelope, await pending.DownloadBlobAsync(confirmedSealed));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Expired_pending_batch_is_hidden_and_the_claimed_sweep_removes_rows_and_objects()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var pending = new OfflinePendingSyncClient(ApiCore.Over(rig.Admin));
            var adminId = (await TestJson.Get(rig.Admin, "/api/me")).GetProperty("userId").GetGuid();
            var bytes = Encoding.UTF8.GetBytes("expiring pending content");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var journal = new List<SyncJournalEntry>();
            journal.Add(SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: Guid.CreateVersion7(), ParentId: rig.RepoId), null,
                new NewDocumentPayload("Expiring", Sha256: sha, FileExtension: ".txt")));
            var batchId = Guid.CreateVersion7();
            var (state, _) = await pending.CreateOrResumeAsync(
                batchId, Guid.NewGuid(), Guid.NewGuid(), "Phone",
                [new OfflinePendingEntryDeclaration(journal[0], Unresolved: true)],
                [new OfflinePendingBlobDeclaration(sha, bytes.Length, "text/plain")]);
            var uploaded = await pending.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)));
            var key = OfflinePendingBatchObjects.Key(rig.TenantId, adminId, batchId, sha);

            using (var scope = _factory.Services.CreateScope())
            {
                var accessor = scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>();
                accessor.TenantId = rig.TenantId;
                var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
                var row = await db.OfflinePendingBatches.SingleAsync(b => b.BatchId == batchId);
                row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                await db.SaveChangesAsync();
            }

            await ExpectRefusalAsync(await rig.Admin.GetAsync(uploaded.SelfHref),
                HttpStatusCode.Gone, "OFFLINE_PENDING_BATCH_EXPIRED");
            Assert.DoesNotContain(await pending.ListAsync(), b => b.BatchId == batchId);

            var swept = await _factory.Services.GetRequiredService<OfflinePendingBatchSweepWorker>()
                .SweepAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.True(swept >= 1);
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
                Assert.Null(await db.OfflinePendingBatches.IgnoreQueryFilters().SingleOrDefaultAsync(b => b.BatchId == batchId));
                Assert.False(await db.OfflinePendingEntries.IgnoreQueryFilters().AnyAsync(e => e.TenantId == rig.TenantId && e.IdempotencyKey == journal[0].IdempotencyKey));
                Assert.False(await scope.ServiceProvider.GetRequiredService<IObjectStorageClient>().ExistsAsync(key));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }
}
