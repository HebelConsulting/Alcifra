using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// Source-exporter initial migration batches (ADR 1231, slice 3): a registered exporter's signed batch of granular
// migration operations applies through the repository-import domain logic into a migration-enabled tenant's new
// repository, with per-entry mappings, audit provenance and target/identity refusals.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class SourceExporterMigrationTests
{
    private readonly E2EApiFactory _factory;

    public SourceExporterMigrationTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_signed_migration_batch_applies_mask_principals_acl_documents_versions_and_annotations()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        Guid serviceAccountId;
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var lookupDb = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var account = await lookupDb.ServiceAccounts.SingleAsync(s => s.OpenIddictApplicationClientId == clientId);
            serviceAccountId = account.Id;
            account.CanImport = true;
            await lookupDb.SaveChangesAsync();
        }

        using var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(
            await SeedAdminAsync(tenantId), "Migration-1234!"));
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        using var signingKey = RSA.Create(2048);
        using var certificate = SelfSignedCertificate("Migration exporter", signingKey);
        var exporterId = await RegisterExporterAsync(admin, serviceAccountId, certificate.ExportCertificatePem(), "Migration exporter");
        await SetMigrationPolicyAsync(admin, enabled: true);

        var sourceArchiveId = Guid.NewGuid();
        var sourceMaskId = Guid.NewGuid();
        var sourceMaskVersionId = Guid.NewGuid();
        var sourceFieldId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var accountingGroupId = Guid.NewGuid();
        var rootFolderId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var annotationId = Guid.NewGuid();
        var commentId = Guid.NewGuid();
        var referenceId = Guid.NewGuid();
        var invoiceBytes = Encoding.UTF8.GetBytes("Invoice INV-1 content");
        var invoiceSha = Convert.ToHexStringLower(SHA256.HashData(invoiceBytes));
        var createdAt = new DateTimeOffset(2015, 1, 6, 9, 0, 0, TimeSpan.Zero);
        var authoredAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var entries = new List<SyncJournalEntry>();

        var maskSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationMask, sourceMaskVersionId),
            SyncOperationKind.MigrationMask, new SyncJournalTarget(), new MigrationMaskPayload(
                sourceMaskId, false,
                new MigrationMaskVersionPayload(sourceMaskVersionId, "Migrated invoice mask", 1, null, null, null),
                [new MigrationFieldPayload(sourceFieldId, "Invoice number", 0, false, false, null, 100, null, null)]));
        var aliceSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationUser, aliceId),
            SyncOperationKind.MigrationUser, new SyncJournalTarget(),
            new MigrationUserPayload(aliceId, $"alice-{Guid.NewGuid():N}@example.test", "Alice Migrated", false, null));
        var groupSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationGroup, accountingGroupId),
            SyncOperationKind.MigrationGroup, new SyncJournalTarget(),
            new MigrationGroupPayload(accountingGroupId, $"Accounting {Guid.NewGuid():N}", null));
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationGroupMembership, accountingGroupId, aliceId),
            SyncOperationKind.MigrationGroupMembership, new SyncJournalTarget(),
            new MigrationGroupMembershipPayload(accountingGroupId, aliceId), [aliceSeq, groupSeq]);
        var rootSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, rootFolderId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: rootFolderId),
            new MigrationDocumentPayload(rootFolderId, null, "Source root folder", null, null, aliceId, null, createdAt,
                BreaksInheritance: false, PersonalOfUserId: null, sourceArchiveId), [aliceSeq]);
        var invoiceSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, invoiceId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: invoiceId),
            new MigrationDocumentPayload(invoiceId, rootFolderId, "Invoice INV-1", sourceMaskVersionId, null, aliceId, null,
                createdAt, BreaksInheritance: true, PersonalOfUserId: null, sourceArchiveId,
                [new MigrationIndexValuePayload(sourceFieldId, "INV-1", 0)], sourceMaskId), [rootSeq, maskSeq, aliceSeq]);
        var versionSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationVersion, versionId),
            SyncOperationKind.MigrationVersion, new SyncJournalTarget(DocumentId: invoiceId, VersionId: versionId),
            new MigrationVersionPayload(versionId, invoiceId, 1, DateOnly.FromDateTime(createdAt.UtcDateTime), createdAt,
                aliceId, null, invoiceSha, ".txt", null, "migrated version", TimeOnly.FromTimeSpan(createdAt.TimeOfDay)), [invoiceSeq, aliceSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationAnnotation, annotationId),
            SyncOperationKind.MigrationAnnotation, new SyncJournalTarget(DocumentId: invoiceId, VersionId: versionId, AnnotationId: annotationId),
            new MigrationAnnotationPayload(annotationId, invoiceId, versionId, 0, 0, 0.1, 0.2, null, null, null, "checked",
                "#ff0000", aliceId, null, createdAt), [invoiceSeq, versionSeq, aliceSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationComment, commentId),
            SyncOperationKind.MigrationComment, new SyncJournalTarget(DocumentId: invoiceId, ChatMessageId: commentId),
            new MigrationCommentPayload(commentId, invoiceId, null, "please double-check", aliceId, null, createdAt), [invoiceSeq, aliceSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationReference, referenceId),
            SyncOperationKind.MigrationReference, new SyncJournalTarget(DocumentId: rootFolderId, ReferenceId: referenceId),
            new MigrationReferencePayload(referenceId, rootFolderId, invoiceId, aliceId, null, createdAt), [rootSeq, invoiceSeq, aliceSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationAcl, $"{invoiceId:N}:{accountingGroupId}"),
            SyncOperationKind.MigrationAcl, new SyncJournalTarget(DocumentId: invoiceId),
            new MigrationAclPayload(invoiceId, null, accountingGroupId, null, true, true, false, false, false, false, false, false, false),
            [invoiceSeq, groupSeq]);

        var repositoryName = $"Migrated archive {Guid.NewGuid():N}";
        var batch = SignMigrationBatch(entries, certificate, exporterId, new TargetSpec(MigrationTargetKind.NewRepository, Name: repositoryName), sourceArchiveId);

        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (state, created) = await sync.CreateOrResumeAsync(
            batch, [new OfflineSyncBlobDeclaration(invoiceSha, invoiceBytes.Length)], CancellationToken.None);
        Assert.True(created);
        Assert.Equal("sourceExporter", state.SignerKind);
        Assert.Equal(exporterId, state.SourceExporterId);
        state = await sync.UploadMissingBlobsAsync(
            state, (_, _) => Task.FromResult<Stream?>(new MemoryStream(invoiceBytes)), CancellationToken.None);
        // Resuming the same signed batch before apply returns the confirmed blob state without re-uploading.
        var (resumed, resumedCreated) = await sync.CreateOrResumeAsync(
            batch, [new OfflineSyncBlobDeclaration(invoiceSha, invoiceBytes.Length)], CancellationToken.None);
        Assert.False(resumedCreated);
        Assert.True(Assert.Single(resumed.Blobs).Received);
        state = await sync.ApplyAsync(resumed, CancellationToken.None);
        Assert.Equal("completed", state.Status);
        Assert.Equal(entries.Count, state.AppliedCount);
        Assert.Equal(0, state.RefusedCount);
        Assert.Equal(0, state.WaitingCount);

        using var verify = _factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var repo = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == null && d.Name == repositoryName);
        Assert.Equal(sourceArchiveId, repo.OriginTenantId);
        Assert.Equal(rootFolderId, repo.OriginDocumentId);
        Assert.Equal("Alice Migrated", (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == repo.CreatedByUserId)).DisplayName);

        var invoice = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == repo.Id);
        Assert.Equal("Invoice INV-1", invoice.Name);
        Assert.True(invoice.BreaksInheritance);
        Assert.Equal(createdAt, invoice.CreatedAt);
        Assert.Equal(invoiceId, invoice.OriginDocumentId);
        var version = await db.DocumentVersions.IgnoreQueryFilters().SingleAsync(v => v.DocumentId == invoice.Id);
        Assert.Equal(1, version.VersionNumber);
        Assert.Equal(invoiceSha, version.Sha256Hash);
        Assert.Equal("migrated version", version.Comment);
        Assert.Equal(createdAt, version.CreatedAt);
        Assert.Equal(DateOnly.FromDateTime(createdAt.UtcDateTime), version.DocumentDate);
        var customMask = await db.MaskVersions.IgnoreQueryFilters().SingleAsync(v => v.Name == "Migrated invoice mask");
        Assert.Equal(customMask.Id, invoice.MaskVersionId);
        var field = await db.FieldDefinitions.IgnoreQueryFilters().SingleAsync(f => f.MaskVersionId == customMask.Id && f.Name == "Invoice number");
        Assert.Equal("INV-1", await db.FieldValues.IgnoreQueryFilters().Where(v => v.DocumentId == invoice.Id && v.FieldDefinitionId == field.Id).Select(v => v.Value).SingleAsync());
        Assert.Equal("checked", (await db.DocumentAnnotations.IgnoreQueryFilters().SingleAsync(a => a.DocumentId == invoice.Id)).Text);
        Assert.Equal("please double-check", (await db.ChatMessages.IgnoreQueryFilters().SingleAsync(c => c.DocumentId == invoice.Id)).Body);
        Assert.Equal(invoice.Id, (await db.DocumentReferences.IgnoreQueryFilters().SingleAsync(r => r.ParentFolderId == repo.Id)).TargetDocumentId);
        var group = await db.Groups.IgnoreQueryFilters().SingleAsync(g => g.Name.StartsWith("Accounting "));
        Assert.True(await db.AclEntries.IgnoreQueryFilters().AnyAsync(a => a.DocumentId == invoice.Id && a.GroupId == group.Id && a.CanSee && a.CanReadContent));
        Assert.True(await db.GroupMemberships.IgnoreQueryFilters().AnyAsync(m => m.GroupId == group.Id && m.UserId == repo.CreatedByUserId!.Value));

        var audit = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(e => e.Action == "Migration.BatchApplied" && e.SyncBatchId == batch.Header.BatchId);
        Assert.Equal("sourceExporter", audit.Origin);
        Assert.Contains("Migration exporter", audit.SyncDeviceName, StringComparison.Ordinal);
        Assert.Contains("archive", audit.SyncDeviceName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(batch.Header.CertificateThumbprint, audit.SyncCertificateThumbprint);

        // A repeated create/resume of the same signed batch is idempotent and returns the completed record.
        var (replayed, againCreated) = await sync.CreateOrResumeAsync(batch, [new OfflineSyncBlobDeclaration(invoiceSha, invoiceBytes.Length)], CancellationToken.None);
        Assert.False(againCreated);
        Assert.Equal("completed", replayed.Status);
        Assert.Equal(entries.Count, replayed.AppliedCount);
    }

    [Fact]
    public async Task Migration_policy_targets_and_caller_identity_are_refused_when_not_allowed()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        Guid serviceAccountId;
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var lookupDb = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var account = await lookupDb.ServiceAccounts.SingleAsync(s => s.OpenIddictApplicationClientId == clientId);
            serviceAccountId = account.Id;
            account.CanImport = true;
            await lookupDb.SaveChangesAsync();
        }

        using var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(
            await SeedAdminAsync(tenantId), "Migration-1234!"));
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        using var signingKey = RSA.Create(2048);
        using var certificate = SelfSignedCertificate("Migration refused exporter", signingKey);
        var exporterId = await RegisterExporterAsync(admin, serviceAccountId, certificate.ExportCertificatePem(), "Migration refused exporter");

        var sourceId = Guid.NewGuid();
        var sourceArchiveId = Guid.NewGuid();
        var entries = new List<SyncJournalEntry>();
        Add(entries, DateTimeOffset.UtcNow, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, sourceId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: sourceId),
            new MigrationDocumentPayload(sourceId, null, "Refused root", null, null, null, null, DateTimeOffset.UtcNow,
                false, null, sourceArchiveId), []);
        var batch = SignMigrationBatch(entries, certificate, exporterId, new TargetSpec(MigrationTargetKind.NewRepository, Name: $"Refused {Guid.NewGuid():N}"), sourceArchiveId);

        // The tenant has not enabled migration yet.
        var root = await TestJson.Get(service, "/api");
        var batchesHref = LinkOf(root, "offlineSyncBatches");
        using var disabled = await service.PostAsJsonAsync(batchesHref, BatchBody(batch, []));
        Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
        Assert.Equal("MIGRATION_NOT_ENABLED", await ErrorCodeAsync(disabled));

        // A tenant administrator enables it; a non-admin is refused and the change is audited.
        await SetMigrationPolicyAsync(admin, enabled: true);
        var policy = await TestJson.Get(admin, "/api/migration-policy");
        Assert.True(policy.GetProperty("enabled").GetBoolean());
        var audit = await TestJson.Get(admin, "/api/audit-events?action=Tenant.MigrationPolicyUpdated");
        Assert.Contains(audit.GetProperty("events").EnumerateArray(), e => e.GetProperty("details").GetString()!.Contains("true"));

        // A user token cannot submit a source-exporter batch.
        var userBatch = SignMigrationBatch(entries, certificate, exporterId, new TargetSpec(MigrationTargetKind.NewRepository, Name: $"User refused {Guid.NewGuid():N}"), sourceArchiveId);
        using var asUser = await admin.PostAsJsonAsync(batchesHref, BatchBody(userBatch, []));
        Assert.Equal(HttpStatusCode.Forbidden, asUser.StatusCode);
        Assert.Equal("MIGRATION_EXPORTER_REFUSED", await ErrorCodeAsync(asUser));

        // An existing folder with a child is refused as a target.
        var repoResponse = await admin.PostAsJsonAsync("/api/repositories", new { name = $"Not empty {Guid.NewGuid():N}" });
        repoResponse.EnsureSuccessStatusCode();
        var nonEmptyFolderId = (await TestJson.Read(repoResponse)).GetProperty("id").GetGuid();
        (await admin.PostAsJsonAsync($"/api/documents/{nonEmptyFolderId}/children", new { name = "Existing child" })).EnsureSuccessStatusCode();
        var nonEmptyBatch = SignMigrationBatch(entries, certificate, exporterId,
            new TargetSpec(MigrationTargetKind.ExistingFolder, Folder: nonEmptyFolderId), sourceArchiveId);
        using var nonEmpty = await service.PostAsJsonAsync(batchesHref, BatchBody(nonEmptyBatch, []));
        Assert.Equal(HttpStatusCode.Conflict, nonEmpty.StatusCode);
        Assert.Equal("MIGRATION_TARGET_NOT_EMPTY", await ErrorCodeAsync(nonEmpty));

        // An existing empty folder is a valid target: the imported root is grafted under it.
        var emptyResponse = await admin.PostAsJsonAsync("/api/repositories", new { name = $"Empty target {Guid.NewGuid():N}" });
        emptyResponse.EnsureSuccessStatusCode();
        var emptyFolderId = (await TestJson.Read(emptyResponse)).GetProperty("id").GetGuid();
        var emptyBatch = SignMigrationBatch(entries, certificate, exporterId,
            new TargetSpec(MigrationTargetKind.ExistingFolder, Folder: emptyFolderId), sourceArchiveId);
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (emptyCreated, emptyIsNew) = await sync.CreateOrResumeAsync(emptyBatch, [], CancellationToken.None);
        Assert.True(emptyIsNew);
        var emptyDone = await sync.ApplyAsync(emptyCreated, CancellationToken.None);
        Assert.Equal("completed", emptyDone.Status);
        var grafted = await TestJson.Get(admin, $"/api/documents/{emptyFolderId}/children");
        Assert.Contains(grafted.GetProperty("children").EnumerateArray(), c => c.GetProperty("name").GetString() == "Refused root");

        // Revoking the exporter refuses its batch.
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var exporter = await db.SourceExporters.SingleAsync(e => e.Id == exporterId);
            exporter.RevokedAt = DateTimeOffset.UtcNow;
            exporter.RevokedByServiceAccountId = serviceAccountId;
            await db.SaveChangesAsync();
        }

        using var revoked = await service.PostAsJsonAsync(batchesHref, BatchBody(batch, []));
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.Equal("MIGRATION_EXPORTER_REFUSED", await ErrorCodeAsync(revoked));
    }

    private static long Add<TPayload>(
        List<SyncJournalEntry> entries, DateTimeOffset authoredAt, Guid key, SyncOperationKind operation,
        SyncJournalTarget target, TPayload payload, IReadOnlyList<long>? dependencies = null)
        where TPayload : notnull
    {
        var entry = SyncJournal.Next(entries, key, operation, target, null, payload, dependencies ?? [], authoredAt);
        entries.Add(entry);
        return entry.Sequence;
    }

    private static OfflineSignedBatch SignMigrationBatch(
        IReadOnlyList<SyncJournalEntry> entries, X509Certificate2 certificate, Guid exporterId, TargetSpec target, Guid sourceArchiveId)
    {
        var header = new OfflineSyncBatchHeader
        {
            BatchId = Guid.CreateVersion7(),
            JournalId = Guid.CreateVersion7(),
            FirstSequence = entries[0].Sequence,
            LastSequence = entries[^1].Sequence,
            EntriesHash = OfflineSyncBatches.EntriesHash(entries),
            SourceExporterId = exporterId,
            SourceArchiveId = sourceArchiveId,
            MigrationTargetKind = target.Kind,
            MigrationTargetFolderId = target.Folder,
            MigrationTargetName = target.Name,
            CertificateThumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        var algorithm = OfflineSignature.AlgorithmFor(certificate);
        var signature = Convert.ToBase64String(OfflineSignature.Sign(certificate, algorithm, header.CanonicalBytes()));
        return new OfflineSignedBatch { Header = header, Algorithm = algorithm, Signature = signature, Entries = entries };
    }

    private static Dictionary<string, object?> BatchBody(OfflineSignedBatch batch, IReadOnlyList<OfflineSyncBlobDeclaration> blobs) => new()
    {
        ["header"] = batch.Header,
        ["algorithm"] = batch.Algorithm,
        ["signature"] = batch.Signature,
        ["entries"] = batch.Entries,
        ["blobs"] = blobs.Select(b => new { sha256 = b.Sha256, sizeBytes = b.SizeBytes, contentType = b.ContentType }).ToList(),
    };

    private async Task<string> SeedAdminAsync(Guid tenantId)
    {
        var email = $"migration-admin-{Guid.NewGuid():N}@example.test";
        await _factory.SeedUserAsync(tenantId, email, "Migration-1234!", "Migration Admin",
            canViewAuditLog: true, canManageServiceAccounts: true, canManageRepositories: true, isTenantAdmin: true);
        return email;
    }

    private static X509Certificate2 SelfSignedCertificate(string subject, RSA key)
    {
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private static async Task<Guid> RegisterExporterAsync(HttpClient admin, Guid serviceAccountId, string certificatePem, string name)
    {
        var root = await TestJson.Get(admin, "/api");
        var href = LinkOf(root, "sourceExporters");
        using var response = await admin.PostAsJsonAsync(href, new
        {
            name,
            sourceSystem = "archive",
            serviceAccountId,
            certificatePem,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await TestJson.Read(response)).GetProperty("id").GetGuid();
    }

    private static async Task SetMigrationPolicyAsync(HttpClient admin, bool enabled)
    {
        var href = LinkOf(await TestJson.Get(admin, "/api"), "migrationPolicy");
        using var read = await admin.GetAsync(href);
        var policy = await TestJson.Read(read);
        var etag = read.Headers.ETag!.Tag;
        using var request = new HttpRequestMessage(HttpMethod.Put, LinkOf(policy, "self"))
        {
            Content = JsonContent.Create(new { enabled }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var write = await admin.SendAsync(request);
        write.EnsureSuccessStatusCode();
    }

    private static string LinkOf(JsonElement resource, string rel) =>
        resource.GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == rel)
            .GetProperty("href").GetString()!;

    private sealed record TargetSpec(MigrationTargetKind Kind, string? Name = null, Guid? Folder = null);

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<JsonElement>(body).TryGetProperty("errorCode", out var code) ? code.GetString() : null;
    }
}
