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
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// Source-exporter sharing-link migration (ADR 1231, slice 6): an incremental exporter batch carries a view-only
// single-document source link and the server creates a new read-only external link with its own token, URL, clamped
// expiry, unlimited accesses and the resolved source sharer as creator. Unresolved sharers, disabled tenants and
// expired links are refused with named codes; no source URL or generated token reaches the audit log or result JSON.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class SourceExporterExternalLinkTests
{
    private readonly E2EApiFactory _factory;

    public SourceExporterExternalLinkTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_view_only_source_link_becomes_a_new_external_link_under_the_resolved_sharer()
    {
        var sut = await SetupAsync();
        var (sourceArchiveId, context, targetId) = await RunInitialMigrationAsync(sut, $"Archive {Guid.NewGuid():N}");
        var bobEmail = $"bob-{Guid.NewGuid():N}@example.test";
        await _factory.SeedUserAsync(sut.TenantId, bobEmail, "Migration-1234!", "Bob Existing", canViewAuditLog: true);
        var bobId = await UserIdByEmailAsync(sut.TenantId, bobEmail);
        await SetExternalLinkSettingsAsync(sut.TenantId, allow: true, maxDays: 30);

        var now = DateTimeOffset.UtcNow;
        var firstSourceLinkId = Guid.NewGuid();
        var secondSourceLinkId = Guid.NewGuid();
        var entries = new List<SyncJournalEntry>();
        var authoredAt = now;
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceExternalLink, firstSourceLinkId),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: context.DocumentId),
            new MigrationSourceExternalLinkPayload(firstSourceLinkId, context.DocumentId, context.AliceSourceId,
                "Alice Migrated", context.AliceEmail, now.AddDays(365)));
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceExternalLink, secondSourceLinkId),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: context.DocumentId),
            new MigrationSourceExternalLinkPayload(secondSourceLinkId, context.DocumentId, null,
                "Bob Existing", bobEmail, now.AddDays(5)));

        var batch = SignBatch(entries, sut.Certificate, sut.ExporterId, sourceArchiveId, targetId);
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(sut.ClientId, sut.Secret));
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (state, _) = await sync.CreateOrResumeAsync(batch, [], CancellationToken.None);
        state = await sync.ApplyAsync(state, CancellationToken.None);
        Assert.True(state.Status == "completed",
            "Entries: " + string.Join("; ", state.Entries.Select(e => $"{e.Sequence}:{e.Status}:{e.ErrorCode}")));
        Assert.Equal(2, state.AppliedCount);

        using var verify = _factory.Services.CreateScope();
        verify.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var db = verify.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var links = await db.ExternalLinks.OrderBy(l => l.ExpiresAt).ToListAsync();
        Assert.Equal(2, links.Count);
        var clamped = Assert.Single(links, l => l.Id == firstSourceLinkId);
        var shortLived = Assert.Single(links, l => l.Id == secondSourceLinkId);
        Assert.Equal(context.DocumentId, clamped.DocumentId);
        Assert.Equal(context.DocumentId, shortLived.DocumentId);
        Assert.Equal(context.AliceUserId, clamped.CreatedByUserId);
        Assert.Equal(bobId, shortLived.CreatedByUserId);
        Assert.Null(clamped.MaxAccesses);
        Assert.Null(shortLived.MaxAccesses);
        Assert.Equal(0, clamped.AccessCount);

        // The source expiry is capped by the tenant's ExternalLinkMaxDays (30); the shorter source expiry survives.
        Assert.True(clamped.ExpiresAt <= now.AddDays(30).AddMinutes(1),
            $"Expected expiry clamped to 30 days, got {clamped.ExpiresAt:O}");
        Assert.True(clamped.ExpiresAt >= now.AddDays(30).AddMinutes(-5),
            $"Expected expiry near 30 days, got {clamped.ExpiresAt:O}");
        Assert.True(shortLived.ExpiresAt <= now.AddDays(5).AddMinutes(1) && shortLived.ExpiresAt >= now.AddDays(5).AddMinutes(-5),
            $"Expected the source expiry to survive, got {shortLived.ExpiresAt:O}");

        // The server generates its own credential; neither the link data nor the audit trail carries it.
        Assert.True(clamped.Token.Length >= 32);
        Assert.NotEqual(clamped.Token, shortLived.Token);
        var audits = await db.AuditEvents.IgnoreQueryFilters()
            .Where(e => e.TenantId == sut.TenantId && e.Action == "ExternalLink.Created").ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a =>
        {
            Assert.Equal("sourceExporter", a.Origin);
            Assert.Equal(batch.Header.BatchId, a.SyncBatchId);
            Assert.Equal(sut.ExporterId, a.SyncDeviceId);
            Assert.Contains("archive", a.SyncDeviceName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(clamped.Token, a.Details ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(shortLived.Token, a.Details ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("https://", a.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });

        var storedEntries = await db.OfflineSyncBatchEntries.IgnoreQueryFilters()
            .Where(e => e.BatchRowId == db.OfflineSyncBatches.IgnoreQueryFilters().Single(b => b.BatchId == batch.Header.BatchId).Id)
            .ToListAsync();
        foreach (var entry in storedEntries)
        {
            Assert.DoesNotContain(clamped.Token, entry.EntryJson, StringComparison.Ordinal);
            Assert.DoesNotContain(clamped.Token, entry.ResultJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(shortLived.Token, entry.ResultJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("https://", entry.EntryJson, StringComparison.OrdinalIgnoreCase);
        }

        // Retrying the same source link id in a new batch (even with a fresh idempotency key) returns the existing
        // link deterministically and creates no duplicate row or audit entry.
        var retryEntries = new List<SyncJournalEntry>();
        Add(retryEntries, authoredAt, Guid.NewGuid(),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: context.DocumentId),
            new MigrationSourceExternalLinkPayload(firstSourceLinkId, context.DocumentId, context.AliceSourceId,
                "Alice Migrated", context.AliceEmail, now.AddDays(365)));
        var retry = SignBatch(retryEntries, sut.Certificate, sut.ExporterId, sourceArchiveId, targetId);
        var (retryState, _) = await sync.CreateOrResumeAsync(retry, [], CancellationToken.None);
        retryState = await sync.ApplyAsync(retryState, CancellationToken.None);
        Assert.Equal("completed", retryState.Status);
        using var verifyRetry = _factory.Services.CreateScope();
        verifyRetry.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var retryDb = verifyRetry.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        Assert.Equal(2, await retryDb.ExternalLinks.CountAsync());
        Assert.Equal(2, await retryDb.AuditEvents.IgnoreQueryFilters().CountAsync(e => e.TenantId == sut.TenantId && e.Action == "ExternalLink.Created"));
    }

    [Fact]
    public async Task Sharing_link_migration_refuses_disabled_tenants_unresolved_sharers_expired_links_and_folders()
    {
        var sut = await SetupAsync();
        var (sourceArchiveId, context, targetId) = await RunInitialMigrationAsync(sut, $"Archive {Guid.NewGuid():N}");
        var bobEmail = $"bob-{Guid.NewGuid():N}@example.test";
        await _factory.SeedUserAsync(sut.TenantId, bobEmail, "Migration-1234!", "Bob Existing");
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(sut.ClientId, sut.Secret));
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var now = DateTimeOffset.UtcNow;

        await SetExternalLinkSettingsAsync(sut.TenantId, allow: false, maxDays: 7);
        var disabledEntries = new List<SyncJournalEntry>();
        var disabledLinkId = Guid.NewGuid();
        Add(disabledEntries, now, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceExternalLink, disabledLinkId),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: context.DocumentId),
            new MigrationSourceExternalLinkPayload(disabledLinkId, context.DocumentId, null, "Bob Existing", bobEmail, now.AddDays(3)));
        var disabled = await ApplyAsync(sync, SignBatch(disabledEntries, sut.Certificate, sut.ExporterId, sourceArchiveId, targetId));
        var disabledEntry = Assert.Single(disabled.Entries);
        Assert.Equal("refused", disabledEntry.Status);
        Assert.Equal("EXTERNAL_LINKS_DISABLED", disabledEntry.ErrorCode);

        await SetExternalLinkSettingsAsync(sut.TenantId, allow: true, maxDays: 7);
        var entries = new List<SyncJournalEntry>();
        var unresolvedLinkId = Guid.NewGuid();
        var expiredLinkId = Guid.NewGuid();
        var folderLinkId = Guid.NewGuid();
        Add(entries, now, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceExternalLink, unresolvedLinkId),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: context.DocumentId),
            new MigrationSourceExternalLinkPayload(unresolvedLinkId, context.DocumentId, Guid.NewGuid(),
                "Nobody Here", $"nobody-{Guid.NewGuid():N}@example.test", now.AddDays(2)));
        Add(entries, now, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceExternalLink, expiredLinkId),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: context.DocumentId),
            new MigrationSourceExternalLinkPayload(expiredLinkId, context.DocumentId, null,
                "Bob Existing", bobEmail, now.AddHours(-1)));
        Add(entries, now, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceExternalLink, folderLinkId),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: context.RepositoryId),
            new MigrationSourceExternalLinkPayload(folderLinkId, context.RepositoryId, null,
                "Bob Existing", bobEmail, now.AddDays(2)));
        var refused = await ApplyAsync(sync, SignBatch(entries, sut.Certificate, sut.ExporterId, sourceArchiveId, targetId));
        Assert.NotEqual("completed", refused.Status);
        Assert.Equal("refused", refused.Entries.Single(e => e.Sequence == 1).Status);
        Assert.Equal("MIGRATION_EXTERNAL_LINK_SHARER_UNRESOLVED", refused.Entries.Single(e => e.Sequence == 1).ErrorCode);
        Assert.Equal("refused", refused.Entries.Single(e => e.Sequence == 2).Status);
        Assert.Equal("MIGRATION_EXTERNAL_LINK_EXPIRED", refused.Entries.Single(e => e.Sequence == 2).ErrorCode);
        Assert.Equal("refused", refused.Entries.Single(e => e.Sequence == 3).Status);
        Assert.Equal("CANNOT_SHARE_FOLDER", refused.Entries.Single(e => e.Sequence == 3).ErrorCode);

        using (var verify = _factory.Services.CreateScope())
        {
            verify.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
            var db = verify.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            Assert.Equal(0, await db.ExternalLinks.CountAsync());
        }

        // The initial-migration verifier refuses the incremental-only external-link operation.
        var initialEntries = new List<SyncJournalEntry>();
        var sourceRootId = Guid.NewGuid();
        var sourceDocId = Guid.NewGuid();
        var sourceLinkId = Guid.NewGuid();
        Add(initialEntries, now, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, sourceRootId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: sourceRootId),
            new MigrationDocumentPayload(sourceRootId, null, "Refused root", null, null, null, null, now, false, null, sourceArchiveId));
        Add(initialEntries, now, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, sourceDocId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: sourceDocId),
            new MigrationDocumentPayload(sourceDocId, sourceRootId, "Refused doc", null, null, null, null, now, false, null, sourceArchiveId));
        Add(initialEntries, now, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceExternalLink, sourceLinkId),
            SyncOperationKind.MigrationSourceExternalLink, new SyncJournalTarget(DocumentId: sourceDocId),
            new MigrationSourceExternalLinkPayload(sourceLinkId, sourceDocId, null, "Nobody", null, now.AddDays(1)));
        var initialBatch = SignMigrationBatch(initialEntries, sut.Certificate, sut.ExporterId, sourceArchiveId, $"Invalid {Guid.NewGuid():N}");
        var root = await TestJson.Get(service, "/api");
        using var response = await service.PostAsJsonAsync(LinkOf(root, "offlineSyncBatches"), new
        {
            header = initialBatch.Header,
            algorithm = initialBatch.Algorithm,
            signature = initialBatch.Signature,
            entries = initialBatch.Entries,
            blobs = Array.Empty<object>(),
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("MIGRATION_BATCH_INVALID", JsonSerializer.Deserialize<JsonElement>(body).GetProperty("errorCode").GetString());
    }

    private static async Task<OfflineSyncBatchState> ApplyAsync(OfflineSyncClient sync, OfflineSignedBatch batch)
    {
        var (state, _) = await sync.CreateOrResumeAsync(batch, [], CancellationToken.None);
        return await sync.ApplyAsync(state, CancellationToken.None);
    }

    private async Task<Setup> SetupAsync()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        Guid serviceAccountId;
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var account = await db.ServiceAccounts.SingleAsync(s => s.OpenIddictApplicationClientId == clientId);
            serviceAccountId = account.Id;
            account.CanImport = true;
            await db.SaveChangesAsync();
        }

        var adminEmail = $"extlink-admin-{Guid.NewGuid():N}@example.test";
        await _factory.SeedUserAsync(tenantId, adminEmail, "Migration-1234!", "Migration Admin",
            canViewAuditLog: true, canManageServiceAccounts: true, canManageRepositories: true, isTenantAdmin: true);
        using var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(adminEmail, "Migration-1234!"));
        using var signingKey = RSA.Create(2048);
        var certificate = SelfSignedCertificate("Link exporter", signingKey);
        var exporterId = await RegisterExporterAsync(admin, serviceAccountId, certificate.ExportCertificatePem(), "Link exporter");
        await SetMigrationPolicyAsync(admin, enabled: true);
        return new Setup(tenantId, clientId, secret, exporterId, certificate);
    }

    private async Task<(Guid SourceArchiveId, InitialContext Context, Guid TargetId)> RunInitialMigrationAsync(Setup sut, string repositoryName)
    {
        var sourceArchiveId = Guid.NewGuid();
        var sourceMaskId = Guid.NewGuid();
        var sourceMaskVersionId = Guid.NewGuid();
        var sourceFieldId = Guid.NewGuid();
        var aliceSourceId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var aliceEmail = $"alice-{Guid.NewGuid():N}@example.test";
        var bytes = Encoding.UTF8.GetBytes("Shareable content");
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var createdAt = new DateTimeOffset(2020, 2, 3, 8, 0, 0, TimeSpan.Zero);
        var authoredAt = new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);
        var entries = new List<SyncJournalEntry>();
        var maskSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationMask, sourceMaskVersionId),
            SyncOperationKind.MigrationMask, new SyncJournalTarget(),
            new MigrationMaskPayload(sourceMaskId, false,
                new MigrationMaskVersionPayload(sourceMaskVersionId, "Link mask", 1, null, null, null),
                [new MigrationFieldPayload(sourceFieldId, "Title", 0, false, false, null, 100, null, null)]));
        var aliceSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationUser, aliceSourceId),
            SyncOperationKind.MigrationUser, new SyncJournalTarget(),
            new MigrationUserPayload(aliceSourceId, aliceEmail, "Alice Migrated", false, null));
        var rootSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, rootId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: rootId),
            new MigrationDocumentPayload(rootId, null, "Source root", null, null, aliceSourceId, null, createdAt, false, null, sourceArchiveId),
            [aliceSeq]);
        var docSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, docId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: docId),
            new MigrationDocumentPayload(docId, rootId, "Shareable document", sourceMaskVersionId, null, aliceSourceId, null,
                createdAt, false, null, sourceArchiveId, [new MigrationIndexValuePayload(sourceFieldId, "One", 0)], sourceMaskId),
            [rootSeq, maskSeq, aliceSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationVersion, versionId),
            SyncOperationKind.MigrationVersion, new SyncJournalTarget(DocumentId: docId, VersionId: versionId),
            new MigrationVersionPayload(versionId, docId, 1, DateOnly.FromDateTime(createdAt.UtcDateTime), createdAt,
                aliceSourceId, null, sha, ".txt", null, "initial", null),
            [docSeq, aliceSeq]);

        var batch = SignMigrationBatch(entries, sut.Certificate, sut.ExporterId, sourceArchiveId, repositoryName);
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(sut.ClientId, sut.Secret));
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (state, _) = await sync.CreateOrResumeAsync(batch, [new OfflineSyncBlobDeclaration(sha, bytes.Length)], CancellationToken.None);
        state = await sync.UploadMissingBlobsAsync(state, (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)), CancellationToken.None);
        state = await sync.ApplyAsync(state, CancellationToken.None);
        Assert.True(state.Status == "completed",
            "Initial: " + string.Join("; ", state.Entries.Select(e => $"{e.Sequence}:{e.Status}:{e.ErrorCode}")));

        var target = Assert.Single(await sync.ListTargetsAsync(CancellationToken.None));
        using var verify = _factory.Services.CreateScope();
        verify.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var db = verify.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var repo = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == null && d.Name == repositoryName);
        var doc = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == repo.Id && d.Name == "Shareable document");
        var alice = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == aliceEmail);
        return (sourceArchiveId, new InitialContext(repo.Id, doc.Id, alice.Id, aliceSourceId, aliceEmail), target.Id);
    }

    private async Task SetExternalLinkSettingsAsync(Guid tenantId, bool allow, int maxDays)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var tenant = await db.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Id == tenantId);
        tenant.AllowExternalLinks = allow;
        tenant.ExternalLinkMaxDays = maxDays;
        await db.SaveChangesAsync();
    }

    private async Task<Guid> UserIdByEmailAsync(Guid tenantId, string email)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        return await db.Users.IgnoreQueryFilters().Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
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

    private static OfflineSignedBatch SignBatch(
        IReadOnlyList<SyncJournalEntry> entries, X509Certificate2 certificate, Guid exporterId,
        Guid sourceArchiveId, Guid targetId)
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
            SourceExporterTargetId = targetId,
            CertificateThumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        var algorithm = OfflineSignature.AlgorithmFor(certificate);
        var signature = Convert.ToBase64String(OfflineSignature.Sign(certificate, algorithm, header.CanonicalBytes()));
        return new OfflineSignedBatch { Header = header, Algorithm = algorithm, Signature = signature, Entries = entries };
    }

    private static OfflineSignedBatch SignMigrationBatch(
        IReadOnlyList<SyncJournalEntry> entries, X509Certificate2 certificate, Guid exporterId,
        Guid sourceArchiveId, string repositoryName)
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
            MigrationTargetKind = MigrationTargetKind.NewRepository,
            MigrationTargetName = repositoryName,
            CertificateThumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        var algorithm = OfflineSignature.AlgorithmFor(certificate);
        var signature = Convert.ToBase64String(OfflineSignature.Sign(certificate, algorithm, header.CanonicalBytes()));
        return new OfflineSignedBatch { Header = header, Algorithm = algorithm, Signature = signature, Entries = entries };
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
        using var response = await admin.PostAsJsonAsync(LinkOf(root, "sourceExporters"), new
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
        using var request = new HttpRequestMessage(HttpMethod.Put, LinkOf(policy, "self"))
        {
            Content = JsonContent.Create(new { enabled }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.Tag);
        using var write = await admin.SendAsync(request);
        write.EnsureSuccessStatusCode();
    }

    private static string LinkOf(JsonElement resource, string rel) =>
        resource.GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == rel)
            .GetProperty("href").GetString()!;

    private sealed record InitialContext(
        Guid RepositoryId, Guid DocumentId, Guid AliceUserId, Guid AliceSourceId, string AliceEmail);

    private sealed class Setup(Guid tenantId, string clientId, string secret, Guid exporterId, X509Certificate2 certificate)
    {
        public Guid TenantId { get; } = tenantId;
        public string ClientId { get; } = clientId;
        public string Secret { get; } = secret;
        public Guid ExporterId { get; } = exporterId;
        public X509Certificate2 Certificate { get; } = certificate;
    }
}
