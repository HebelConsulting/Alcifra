using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.EndToEndTests;

// Offline write-back slice 7 (ADR 1230): sealed-mask content round-trips as an opaque CMS envelope sealed by the
// client to the audience the server supplies at sync; the core never opens the envelope.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task Offline_version_of_a_sealed_document_round_trips_as_an_opaque_envelope()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            await EnrollReaderCertificateAsync(rig);
            var core = ApiCore.Over(rig.Admin);
            var sync = new OfflineSyncClient(core);
            var audiences = new OfflineSealAudienceClient(core);

            var sealedDocId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Sealed {Guid.NewGuid():N}", maskId = SealedDocument.MaskId })).GetProperty("id").GetGuid();
            var audience = await audiences.GetForDocumentAsync(sealedDocId);
            Assert.Equal(sealedDocId, audience.DocumentId);
            Assert.Equal("sealed-document", audience.Kind);
            Assert.Contains(audience.Recipients, r => r.CertificatePems.Count > 0);

            var plaintext = Encoding.UTF8.GetBytes("sealed offline secret");
            var envelope = audience.Seal(plaintext, "text/plain", "secret.txt");
            var envelopeSha = Convert.ToHexStringLower(SHA256.HashData(envelope));
            var now = DateTimeOffset.UtcNow;
            var versionEntry = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: sealedDocId, VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(), new NewVersionPayload(envelopeSha, SealedDocument.FileExtension, Comment: "sealed offline"),
                authoredAt: now);

            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), [versionEntry]);
            var declaration = new[] { new OfflineSyncBlobDeclaration(envelopeSha, envelope.Length, "application/pkcs7-mime") };
            var (state, _) = await sync.CreateOrResumeAsync(batch, declaration);
            var uploaded = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(envelope)));
            var applied = await sync.ApplyAsync(uploaded);

            Assert.Equal("completed", applied.Status);
            var version = Assert.Single(await VersionsAsync(rig, sealedDocId));
            Assert.Equal(envelopeSha, version.GetProperty("sha256Hash").GetString());
            Assert.Equal(SealedDocument.FileExtension, version.GetProperty("fileExtension").GetString());

            // Plaintext for a sealed mask is refused, leaving no version behind.
            var currentVersionId = version.GetProperty("id").GetGuid();
            var plainBytes = Encoding.UTF8.GetBytes("not an envelope");
            var plainSha = Convert.ToHexStringLower(SHA256.HashData(plainBytes));
            var plainEntry = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: sealedDocId, VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(VersionId: currentVersionId, Sha256: envelopeSha),
                new NewVersionPayload(plainSha, ".txt"), authoredAt: now.AddSeconds(1));
            var plainBatch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), [plainEntry]);
            var plainDeclaration = new[] { new OfflineSyncBlobDeclaration(plainSha, plainBytes.Length, "text/plain") };
            var (plainState, _) = await sync.CreateOrResumeAsync(plainBatch, plainDeclaration);
            var plainUploaded = await sync.UploadMissingBlobsAsync(plainState,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(plainBytes)));
            var refused = await sync.ApplyAsync(plainUploaded);
            var refusedEntry = Assert.Single(refused.Entries);
            Assert.Equal("refused", refusedEntry.Status);
            Assert.Equal("CONTENT_NOT_SEALED", refusedEntry.ErrorCode);
            Assert.Single(await VersionsAsync(rig, sealedDocId));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task Offline_new_sealed_document_seals_to_the_servers_proposed_audience()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            var (signingKey, _) = await EnrollOfflineSigningAsync(rig);
            await EnrollReaderCertificateAsync(rig);
            var core = ApiCore.Over(rig.Admin);
            var sync = new OfflineSyncClient(core);
            var audiences = new OfflineSealAudienceClient(core);

            var audience = await audiences.GetForNewDocumentAsync(rig.RepoId, SealedDocument.MaskId);
            Assert.Equal("proposed-sealed-document", audience.Kind);
            Assert.NotEmpty(audience.Recipients.SelectMany(r => r.CertificatePems));

            var envelope = audience.Seal(Encoding.UTF8.GetBytes("brand new sealed content"), "text/plain", "new.txt");
            var envelopeSha = Convert.ToHexStringLower(SHA256.HashData(envelope));
            var proposedDoc = Guid.CreateVersion7();
            var proposedVersion = Guid.CreateVersion7();
            var sealedMaskVersionId = await CurrentMaskVersionIdAsync(rig.TenantId, SealedDocument.MaskId);
            var name = $"Offline sealed {Guid.NewGuid():N}";
            var entry = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewDocument,
                new SyncJournalTarget(DocumentId: proposedDoc, ParentId: rig.RepoId, VersionId: proposedVersion), null,
                new NewDocumentPayload(name, MaskVersionId: sealedMaskVersionId, Sha256: envelopeSha,
                    FileExtension: SealedDocument.FileExtension, Comment: "sealed new"), authoredAt: DateTimeOffset.UtcNow);
            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), [entry]);
            var declaration = new[] { new OfflineSyncBlobDeclaration(envelopeSha, envelope.Length, "application/pkcs7-mime") };
            var (state, _) = await sync.CreateOrResumeAsync(batch, declaration);
            var uploaded = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(envelope)));
            var applied = await sync.ApplyAsync(uploaded);

            Assert.Equal("completed", applied.Status);
            var created = Assert.Single(await ChildrenAsync(rig, rig.RepoId), d => d.GetProperty("id").GetGuid() == proposedDoc);
            Assert.Equal(name, created.GetProperty("name").GetString());
            var version = Assert.Single(await VersionsAsync(rig, proposedDoc));
            Assert.Equal(envelopeSha, version.GetProperty("sha256Hash").GetString());
            var storedAudience = await TestJson.Get(rig.Admin, $"/api/documents/{proposedDoc}/audience");
            Assert.Contains(storedAudience.GetProperty("recipients").EnumerateArray(),
                r => r.GetProperty("certificatePems").GetArrayLength() > 0);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    private async Task EnrollReaderCertificateAsync(Rig rig)
    {
        var adminId = (await TestJson.Get(rig.Admin, "/api/me")).GetProperty("userId").GetGuid();
        await TestJson.Put(rig.Owner, $"/api/documents/{rig.RepoId}/acl-entries/users/{adminId}",
            new { canSee = true, canReadContent = true });
        var root = Links(await TestJson.Get(rig.Admin, "/api"));
        await TestJson.Post(rig.Admin, root["certificates"], new
        {
            certificatePem = SelfSigned("admin reader", rig.AdminEmail),
            label = "Admin reader",
        });
    }
}
