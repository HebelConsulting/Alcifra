using System.Security.Cryptography;
using System.Text;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Alcifra.EndToEndTests;

// Offline write-back slice 7 (ADR 1230): a strict-tier tenant's offline version travels through the existing
// encrypting storage door; the archived object is wrapped at rest and its plaintext hash/size are what the server
// files, while the core never opens a sealed-mask envelope.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task Offline_version_on_a_strict_tenant_is_written_through_the_encrypting_door()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var tenantId = await _factory.SeedTenantNamedAsync(E2EApiFactory.StrictTenantName);
            var (clientId, secret) = await _factory.SeedServiceAccountInTenantAsync(tenantId, canManageRepositories: true);
            var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
            var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"Strict sync {Guid.NewGuid():N}" }))
                .GetProperty("id").GetGuid();
            var email = $"strict-sync-{Guid.NewGuid():N}@e2e.local";
            var adminId = await _factory.SeedUserAsync(tenantId, email, "strict-1234", "Strict Sync",
                canManageRepositories: true, isTenantAdmin: true, canManageServiceAccounts: true);
            await _factory.GrantTenantAdminAsync(email);
            var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "strict-1234"));
            await TestJson.Put(owner, $"/api/documents/{repoId}/acl-entries/users/{adminId}",
                new { canSee = true, canReadContent = true, canEditContent = true, canCreateSubItems = true });

            await SetOfflineSigningSettingsAsync(admin, selfService: false, offlineSigning: true, repoId);
            var deviceId = Guid.NewGuid();
            using var rsa = RSA.Create(2048);
            var pem = SigningCertificate("strict-sync", email, rsa);
            var holding = Holding(pem, rsa);
            await TestJson.Post(admin, "/api/certificates", new
            {
                certificatePem = pem,
                label = "Strict sync key",
                purpose = "offlineSigning",
                deviceId,
                deviceName = "Strict workstation",
            });
            var signingKey = new MemorySigningKey(holding, deviceId);

            var core = ApiCore.Over(admin);
            var sync = new OfflineSyncClient(core);
            var documentId = (await TestJson.Post(admin, $"/api/documents/{repoId}/children",
                new { name = $"Strict offline {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            var plaintext = Encoding.UTF8.GetBytes("strict offline content");
            var sha = Convert.ToHexStringLower(SHA256.HashData(plaintext));
            var entry = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.NewVersion,
                new SyncJournalTarget(DocumentId: documentId, VersionId: Guid.CreateVersion7()),
                new SyncJournalBase(), new NewVersionPayload(sha, ".txt", Comment: "strict offline"),
                authoredAt: DateTimeOffset.UtcNow);
            var batch = await new OfflineBatchSigner(signingKey).SignAsync(Guid.NewGuid(), [entry]);
            var declaration = new[] { new OfflineSyncBlobDeclaration(sha, plaintext.Length, "text/plain") };
            var (state, _) = await sync.CreateOrResumeAsync(batch, declaration);
            var uploaded = await sync.UploadMissingBlobsAsync(state,
                (_, _) => Task.FromResult<Stream?>(new MemoryStream(plaintext)));
            var applied = await sync.ApplyAsync(uploaded);

            Assert.Equal("completed", applied.Status);
            var rig = new Rig(owner, admin, admin, tenantId, repoId);
            var versions = await VersionsAsync(rig, documentId);
            var version = Assert.Single(versions);
            Assert.Equal(sha, version.GetProperty("sha256Hash").GetString());
            Assert.Equal(plaintext.Length, version.GetProperty("sizeBytes").GetInt64());

            using var scope = _factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var objectKey = await db.DocumentVersions
                .Where(v => v.DocumentId == documentId && v.Sha256Hash == sha)
                .Select(v => v.ObjectKey).SingleAsync();
            var info = await scope.ServiceProvider.GetRequiredService<IObjectStorageClient>()
                .GetObjectInfoAsync(objectKey);
            Assert.True(info.Metadata.Keys.Any(k => k is "alcifra-wrapped-dek" or "sa-wrapped-dek"),
                "The strict-tier version must be wrapped at rest through the encrypting door.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }
}
