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

// Source-exporter incremental batches (ADR 1242, slice 4): registered target scope, normal edits/moves/deletes,
// provenance-preserving creates, ACL full-set replacement, mask schema versions, conflict/refusal reporting.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class SourceExporterIncrementalTests
{
    private readonly E2EApiFactory _factory;

    public SourceExporterIncrementalTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task An_incremental_batch_updates_content_versions_acl_and_an_owned_mask_within_the_registered_target()
    {
        var sut = await SetupAsync();
        var (sourceArchiveId, initial, repositoryName) = await RunInitialMigrationAsync(sut, withMaskField: true);

        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var repo = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == null && d.Name == repositoryName);
        var invoice = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == repo.Id);
        var initialVersion = await db.DocumentVersions.IgnoreQueryFilters().SingleAsync(v => v.DocumentId == invoice.Id);
        var mask = await db.MaskVersions.IgnoreQueryFilters().SingleAsync(v => v.TenantId == sut.TenantId && v.Name == sut.MaskName);
        var field = await db.FieldDefinitions.IgnoreQueryFilters().SingleAsync(f => f.MaskVersionId == mask.Id && f.Name == "Invoice number");
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == invoice.CreatedByUserId);
        var groupId = (await db.AclEntries.IgnoreQueryFilters().SingleAsync(a => a.DocumentId == invoice.Id)).GroupId!.Value;
        var group = await db.Groups.IgnoreQueryFilters().SingleAsync(g => g.Id == groupId);
        var initialMaskEntry = initial.Entries.Single(e => e.Operation == (int)SyncOperationKind.MigrationMask);
        var initialMaskMap = MigrationOperations.ParseResult(initialMaskEntry.ResultJson)!;
        var initialMaskFp = initialMaskMap.Fingerprint!;
        var initialAclFp = OfflineSyncFingerprint.AclSet(true, [new MigrationAclGrantPayload(null, group.Id, null,
            true, true, false, false, false, false, false, false, false)]);

        var newBytes = Encoding.UTF8.GetBytes("Invoice INV-1 v2 content");
        var newSha = Convert.ToHexStringLower(SHA256.HashData(newBytes));
        var newVersionSourceId = Guid.NewGuid();
        var entries = new List<SyncJournalEntry>();
        var authoredAt = new DateTimeOffset(2026, 12, 22, 13, 0, 0, TimeSpan.Zero);

        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.Rename, $"rename-{Guid.NewGuid():N}"),
            SyncOperationKind.Rename, new SyncJournalTarget(DocumentId: invoice.Id),
            new RenamePayload("Invoice INV-1 renamed"), new SyncJournalBase(DocumentEtag: Quote(invoice.ConcurrencyToken)));
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.IndexFieldSet, $"index-{Guid.NewGuid():N}"),
            SyncOperationKind.IndexFieldSet, new SyncJournalTarget(DocumentId: invoice.Id, FieldDefinitionId: field.Id),
            new IndexFieldPayload(["INV-2"]), new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.IndexField(["INV-1"])));
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceVersion, newVersionSourceId),
            SyncOperationKind.MigrationSourceVersion, new SyncJournalTarget(DocumentId: invoice.Id, VersionId: newVersionSourceId),
            new MigrationSourceVersionPayload(newVersionSourceId, invoice.Id, DateOnly.FromDateTime(authoredAt.UtcDateTime), null,
                authoredAt, user.Id, null, newSha, ".txt", null, "second version"),
            new SyncJournalBase(VersionId: initialVersion.Id, Sha256: initialVersion.Sha256Hash));
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationMaskUpdate, initialMaskMap.EntityId!.Value),
            SyncOperationKind.MigrationMaskUpdate, new SyncJournalTarget(),
            new MigrationMaskUpdatePayload(sut.SourceMaskId, sut.SourceMaskVersionId, sut.MaskName, null, null, null,
                [
                    new MigrationFieldPayload(sut.SourceFieldId, "Invoice number", 0, false, false, null, 100, null, null),
                    new MigrationFieldPayload(sut.DescriptionFieldId, "Description", 0, false, false, null, null, null, null),
                    new MigrationFieldPayload(Guid.NewGuid(), "Amount", 1, false, false, null, null, "0", "1000000"),
                ]),
            new SyncJournalBase(ItemFingerprint: initialMaskFp));
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationAclSet, $"acl-{Guid.NewGuid():N}"),
            SyncOperationKind.MigrationAclSet, new SyncJournalTarget(DocumentId: invoice.Id),
            new MigrationAclSetPayload(invoice.Id, true,
                [
                    new MigrationAclGrantPayload(null, group.Id, null, true, true, false, false, false, false, false, false, false),
                    new MigrationAclGrantPayload(user.Id, null, null, true, true, false, false, false, false, false, false, false),
                ]),
            new SyncJournalBase(ItemFingerprint: initialAclFp));

        var incremental = SignBatch(entries, sut.Certificate, sut.ExporterId, sourceArchiveId, sut.TargetId);
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(sut.ClientId, sut.Secret));
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (state, created) = await sync.CreateOrResumeAsync(incremental,
            [new OfflineSyncBlobDeclaration(newSha, newBytes.Length)], CancellationToken.None);
        Assert.True(created);
        state = await sync.UploadMissingBlobsAsync(state, (_, _) => Task.FromResult<Stream?>(new MemoryStream(newBytes)), CancellationToken.None);
        state = await sync.ApplyAsync(state, CancellationToken.None);

        Assert.True(state.Status == "completed",
            "Entries: " + string.Join("; ", state.Entries.Select(e => $"{e.Sequence}:{e.Status}:{e.ErrorCode}")));
        Assert.Equal(entries.Count, state.AppliedCount);
        Assert.Equal(0, state.RefusedCount);

        using var verify = _factory.Services.CreateScope();
        verify.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var verifyDb = verify.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var updated = await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == invoice.Id);
        Assert.Equal("Invoice INV-1 renamed", updated.Name);
        var versions = await verifyDb.DocumentVersions.IgnoreQueryFilters().Where(v => v.DocumentId == invoice.Id).OrderBy(v => v.VersionNumber).ToListAsync();
        Assert.Equal(2, versions.Count);
        Assert.Equal(newSha, versions[1].Sha256Hash);
        Assert.Equal(2, versions[1].VersionNumber);
        Assert.Equal("second version", versions[1].Comment);
        Assert.Equal(user.Id, versions[1].CreatedByUserId);

        var newMaskVersions = await verifyDb.MaskVersions.IgnoreQueryFilters().Where(v => v.TenantId == sut.TenantId && v.MaskId == mask.MaskId).OrderBy(v => v.VersionNumber).ToListAsync();
        Assert.Equal(2, newMaskVersions.Count);
        Assert.True(newMaskVersions[1].IsCurrent);
        Assert.False(newMaskVersions[0].IsCurrent);
        Assert.Equal(newMaskVersions[1].Id, (await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == invoice.Id)).MaskVersionId);
        var amountField = await verifyDb.FieldDefinitions.IgnoreQueryFilters().SingleAsync(f => f.MaskVersionId == newMaskVersions[1].Id && f.Name == "Amount");
        Assert.Equal((int)Alcifra.Domain.Masks.FieldDataType.Number, (int)amountField.DataType);
        var carriedField = await verifyDb.FieldDefinitions.IgnoreQueryFilters().SingleAsync(f => f.MaskVersionId == newMaskVersions[1].Id && f.Name == "Invoice number");
        var carriedValues = await verifyDb.FieldValues.IgnoreQueryFilters()
            .Where(v => v.DocumentId == invoice.Id && v.FieldDefinitionId == carriedField.Id).Select(v => v.Value).ToListAsync();
        Assert.Equal(OfflineSyncFingerprint.IndexField(["INV-2"]), OfflineSyncFingerprint.IndexField(carriedValues));

        var aclRows = await verifyDb.AclEntries.IgnoreQueryFilters().Where(a => a.DocumentId == invoice.Id).ToListAsync();
        Assert.Equal(2, aclRows.Count);
        Assert.Contains(aclRows, a => a.UserId == user.Id && a.CanSee && a.CanReadContent);

        // The directory listing exposes the registered target to the exporter service account.
        var targets = await sync.ListTargetsAsync(CancellationToken.None);
        Assert.Contains(targets, t => t.Id == sut.TargetId && t.TargetRootDocumentId == repo.Id && t.SourceArchiveId == sourceArchiveId);
    }

    [Fact]
    public async Task Incremental_entries_outside_the_target_and_stale_base_are_refused_or_conflicted()
    {
        var sut = await SetupAsync();
        var (sourceArchiveId, _, repositoryName) = await RunInitialMigrationAsync(sut, withMaskField: false);
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var repo = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == null && d.Name == repositoryName);
        var invoice = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == repo.Id);

        // An admin-created document outside the target must not be touched by an exporter batch.
        using var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(
            await SeedAdminAsync(sut.TenantId), "Migration-1234!"));
        using var created = await admin.PostAsJsonAsync("/api/repositories", new { name = $"Unrelated {Guid.NewGuid():N}" });
        created.EnsureSuccessStatusCode();
        var outsideId = (await TestJson.Read(created)).GetProperty("id").GetGuid();

        var entries = new List<SyncJournalEntry>();
        var authoredAt = DateTimeOffset.UtcNow;
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.Rename, $"outside-{Guid.NewGuid():N}"),
            SyncOperationKind.Rename, new SyncJournalTarget(DocumentId: outsideId),
            new RenamePayload("Touched by exporter"), new SyncJournalBase(DocumentEtag: $"\"{Guid.NewGuid()}\""));
        var staleEtag = $"\"{Guid.NewGuid()}\"";
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.Rename, $"stale-{Guid.NewGuid():N}"),
            SyncOperationKind.Rename, new SyncJournalTarget(DocumentId: invoice.Id),
            new RenamePayload("Renamed on stale base"), new SyncJournalBase(DocumentEtag: staleEtag));
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationUserUpdate, Guid.NewGuid()),
            SyncOperationKind.MigrationUserUpdate, new SyncJournalTarget(),
            new MigrationUserUpdatePayload(Guid.NewGuid(), "Nobody", false, null),
            new SyncJournalBase(ItemFingerprint: "not-owned"));

        var incremental = SignBatch(entries, sut.Certificate, sut.ExporterId, sourceArchiveId, sut.TargetId);
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(sut.ClientId, sut.Secret));
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (state, _) = await sync.CreateOrResumeAsync(incremental, [], CancellationToken.None);
        state = await sync.ApplyAsync(state, CancellationToken.None);
        Assert.NotEqual("completed", state.Status);
        var detail = string.Join("; ", state.Entries.Select(e => $"{e.Sequence}:{e.Status}:{e.ErrorCode}"));
        Assert.True(state.RefusedCount + state.ConflictedCount == 3, detail);
        Assert.True(state.Entries.Single(e => e.Sequence == 1).ErrorCode == "MIGRATION_DOCUMENT_OUTSIDE_TARGET", detail);
        Assert.True(state.Entries.Single(e => e.Sequence == 2).Status == "conflicted", detail);
        Assert.True(state.Entries.Single(e => e.Sequence == 3).ErrorCode == "MIGRATION_ENTITY_NOT_OWNED", detail);

        using var verify = _factory.Services.CreateScope();
        verify.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var verifyDb = verify.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        Assert.StartsWith("Unrelated ", (await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == outsideId)).Name);
        Assert.Equal("Invoice INV-1", (await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == invoice.Id)).Name);
    }

    [Fact]
    public async Task Incremental_creates_preserve_provenance_and_a_legal_hold_refuses_deletion()
    {
        var sut = await SetupAsync();
        var (sourceArchiveId, _, repositoryName) = await RunInitialMigrationAsync(sut, withMaskField: false);
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var repo = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == null && d.Name == repositoryName);
        var invoice = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == repo.Id);
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == invoice.CreatedByUserId);
        var maskVersion = await db.MaskVersions.IgnoreQueryFilters().SingleAsync(v => v.TenantId == sut.TenantId && v.Name == sut.MaskName && v.IsCurrent);

        var folderSourceId = Guid.NewGuid();
        var docSourceId = Guid.NewGuid();
        var versionSourceId = Guid.NewGuid();
        var annotationSourceId = Guid.NewGuid();
        var commentSourceId = Guid.NewGuid();
        var referenceSourceId = Guid.NewGuid();
        var content = Encoding.UTF8.GetBytes("created incrementally");
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var createdAt = new DateTimeOffset(2016, 4, 5, 10, 15, 0, TimeSpan.Zero);
        var authoredAt = new DateTimeOffset(2026, 12, 22, 14, 0, 0, TimeSpan.Zero);
        var entries = new List<SyncJournalEntry>();
        var folderSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceDocument, folderSourceId),
            SyncOperationKind.MigrationSourceDocument, new SyncJournalTarget(DocumentId: folderSourceId),
            new MigrationSourceDocumentPayload(folderSourceId, repo.Id, "Incremental folder", null, null, null, user.Id, null, createdAt, false, null));
        var docSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceDocument, docSourceId),
            SyncOperationKind.MigrationSourceDocument, new SyncJournalTarget(DocumentId: docSourceId),
            new MigrationSourceDocumentPayload(docSourceId, folderSourceId, "Incremental document", maskVersion.Id, maskVersion.MaskId, null,
                user.Id, null, createdAt, false, null), dependencies: [folderSeq]);
        var versionSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceVersion, versionSourceId),
            SyncOperationKind.MigrationSourceVersion, new SyncJournalTarget(DocumentId: docSourceId, VersionId: versionSourceId),
            new MigrationSourceVersionPayload(versionSourceId, docSourceId, DateOnly.FromDateTime(createdAt.UtcDateTime), null, createdAt,
                user.Id, null, sha, ".txt", null, "created version"), dependencies: [docSeq]);
        var annotationSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceAnnotation, annotationSourceId),
            SyncOperationKind.MigrationSourceAnnotation,
            new SyncJournalTarget(DocumentId: docSourceId, VersionId: versionSourceId, AnnotationId: annotationSourceId),
            new MigrationSourceAnnotationPayload(annotationSourceId, docSourceId, versionSourceId, 0, (int)Alcifra.Domain.Documents.AnnotationKind.Note,
                0.1, 0.2, null, null, null, "incremental note", "#ffcc00", user.Id, null, createdAt),
            dependencies: [docSeq, versionSeq]);
        var commentSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceComment, commentSourceId),
            SyncOperationKind.MigrationSourceComment, new SyncJournalTarget(DocumentId: docSourceId, ChatMessageId: commentSourceId),
            new MigrationSourceCommentPayload(commentSourceId, docSourceId, null, "incremental comment", user.Id, null, createdAt),
            dependencies: [docSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationSourceReference, referenceSourceId),
            SyncOperationKind.MigrationSourceReference, new SyncJournalTarget(DocumentId: docSourceId, ReferenceId: referenceSourceId),
            new MigrationSourceReferencePayload(referenceSourceId, repo.Id, docSourceId, user.Id, null, createdAt),
            dependencies: [docSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.Move, $"move-{Guid.NewGuid():N}"),
            SyncOperationKind.Move, new SyncJournalTarget(DocumentId: invoice.Id),
            new MovePayload(folderSourceId), new SyncJournalBase(DocumentEtag: Quote(invoice.ConcurrencyToken)), dependencies: [folderSeq]);

        var batch = SignBatch(entries, sut.Certificate, sut.ExporterId, sourceArchiveId, sut.TargetId);
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(sut.ClientId, sut.Secret));
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (state, _) = await sync.CreateOrResumeAsync(batch, [new OfflineSyncBlobDeclaration(sha, content.Length)], CancellationToken.None);
        state = await sync.UploadMissingBlobsAsync(state, (_, _) => Task.FromResult<Stream?>(new MemoryStream(content)), CancellationToken.None);
        state = await sync.ApplyAsync(state, CancellationToken.None);
        Assert.True(state.Status == "completed",
            "Entries: " + string.Join("; ", state.Entries.Select(e => $"{e.Sequence}:{e.Status}:{e.ErrorCode}")));
        Assert.Equal(entries.Count, state.AppliedCount);

        using var verify = _factory.Services.CreateScope();
        verify.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var verifyDb = verify.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var folder = await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.ParentId == repo.Id && d.Name == "Incremental folder");
        var createdDoc = await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Name == "Incremental document");
        var createdVersion = await verifyDb.DocumentVersions.IgnoreQueryFilters().SingleAsync(v => v.DocumentId == createdDoc.Id);
        Assert.Equal((user.Id, createdAt), (createdDoc.CreatedByUserId, createdDoc.CreatedAt));
        Assert.Equal((sourceArchiveId, docSourceId), (createdDoc.OriginTenantId, createdDoc.OriginDocumentId));
        Assert.Equal((sha, user.Id, createdAt), (createdVersion.Sha256Hash, createdVersion.CreatedByUserId, createdVersion.CreatedAt));
        var annotation = await verifyDb.DocumentAnnotations.IgnoreQueryFilters().SingleAsync(a => a.DocumentId == createdDoc.Id);
        Assert.Equal((user.Id, createdAt), (annotation.CreatedByUserId, annotation.CreatedAt));
        var comment = await verifyDb.ChatMessages.IgnoreQueryFilters().SingleAsync(c => c.DocumentId == createdDoc.Id);
        Assert.Equal((user.Id, createdAt), (comment.CreatedByUserId, comment.CreatedAt));
        Assert.True(await verifyDb.DocumentReferences.IgnoreQueryFilters().AnyAsync(r => r.ParentFolderId == repo.Id && r.TargetDocumentId == createdDoc.Id));
        Assert.Equal(folder.Id, (await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == invoice.Id)).ParentId);
        Assert.Equal(folder.Id, createdDoc.ParentId);

        // The target's server-side base projection answers the lost-checkpoint recovery read.
        var target = Assert.Single(await sync.ListTargetsAsync(CancellationToken.None), t => t.Id == sut.TargetId);
        Assert.NotNull(target.StateHref);
        var projection = await sync.GetTargetStateAsync(target, CancellationToken.None);
        var documents = projection.GetProperty("documents").EnumerateArray().ToList();
        Assert.Contains(documents, d => d.GetProperty("sourceId").GetGuid() == docSourceId);
        Assert.Contains(documents, d => d.GetProperty("sourceId").GetGuid() == folderSourceId);

        // A hold placed in Alcifra refuses the source's deletion instead of silently dropping the item.
        var moved = await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == invoice.Id);
        using (var holdScope = _factory.Services.CreateScope())
        {
            holdScope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
            var holdDb = holdScope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var hold = new Alcifra.Domain.LegalHolds.LegalHold
            {
                Id = Guid.NewGuid(),
                TenantId = sut.TenantId,
                Name = "Incremental hold",
                PlacedByUserId = user.Id,
                PlacedAt = DateTimeOffset.UtcNow,
            };
            holdDb.LegalHolds.Add(hold);
            holdDb.LegalHoldItems.Add(new Alcifra.Domain.LegalHolds.LegalHoldItem
            {
                Id = Guid.NewGuid(),
                TenantId = sut.TenantId,
                LegalHoldId = hold.Id,
                DocumentId = invoice.Id,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await holdDb.SaveChangesAsync();
        }

        var deleteEntries = new List<SyncJournalEntry>();
        Add(deleteEntries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.Delete, $"delete-{Guid.NewGuid():N}"),
            SyncOperationKind.Delete, new SyncJournalTarget(DocumentId: invoice.Id),
            new SyncEmptyPayload(), new SyncJournalBase(DocumentEtag: Quote(moved.ConcurrencyToken)));
        var deleteBatch = SignBatch(deleteEntries, sut.Certificate, sut.ExporterId, sourceArchiveId, sut.TargetId);
        var (deleteState, _) = await sync.CreateOrResumeAsync(deleteBatch, [], CancellationToken.None);
        deleteState = await sync.ApplyAsync(deleteState, CancellationToken.None);
        var refused = Assert.Single(deleteState.Entries);
        Assert.Equal("refused", refused.Status);
        Assert.Contains("LEGAL_HOLD", refused.ErrorCode ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        using var finalScope = _factory.Services.CreateScope();
        finalScope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = sut.TenantId;
        var finalDb = finalScope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        Assert.Null((await finalDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == invoice.Id)).DeletedAt);
    }


    private async Task<(Guid SourceArchiveId, OfflineSyncBatchState Initial, string RepositoryName)> RunInitialMigrationAsync(
        Setup sut, bool withMaskField)
    {
        var sourceArchiveId = Guid.NewGuid();
        sut.SourceMaskId = Guid.NewGuid();
        sut.SourceMaskVersionId = Guid.NewGuid();
        sut.SourceFieldId = Guid.NewGuid();
        sut.DescriptionFieldId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var rootFolderId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes("Invoice INV-1 content");
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var createdAt = new DateTimeOffset(2015, 1, 6, 9, 0, 0, TimeSpan.Zero);
        var entries = new List<SyncJournalEntry>();
        var authoredAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var fields = withMaskField
            ? new List<MigrationFieldPayload>
            {
                new(sut.SourceFieldId, "Invoice number", 0, false, false, null, 100, null, null),
                new(sut.DescriptionFieldId, "Description", 0, false, false, null, null, null, null),
            }
            : [new(sut.SourceFieldId, "Invoice number", 0, false, false, null, 100, null, null)];
        var maskSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationMask, sut.SourceMaskVersionId),
            SyncOperationKind.MigrationMask, new SyncJournalTarget(),
            new MigrationMaskPayload(sut.SourceMaskId, false,
                new MigrationMaskVersionPayload(sut.SourceMaskVersionId, sut.MaskName, 1, null, null, null), fields));
        var aliceSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationUser, aliceId),
            SyncOperationKind.MigrationUser, new SyncJournalTarget(),
            new MigrationUserPayload(aliceId, $"alice-{Guid.NewGuid():N}@example.test", "Alice Migrated", false, null));
        var groupSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationGroup, groupId),
            SyncOperationKind.MigrationGroup, new SyncJournalTarget(),
            new MigrationGroupPayload(groupId, $"Accounting {Guid.NewGuid():N}", null));
        var rootSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, rootFolderId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: rootFolderId),
            new MigrationDocumentPayload(rootFolderId, null, "Source root folder", null, null, aliceId, null, createdAt, false, null, sourceArchiveId), dependencies: [aliceSeq]);
        var invoiceSeq = Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationDocument, invoiceId),
            SyncOperationKind.MigrationDocument, new SyncJournalTarget(DocumentId: invoiceId),
            new MigrationDocumentPayload(invoiceId, rootFolderId, "Invoice INV-1", sut.SourceMaskVersionId, null, aliceId, null, createdAt,
                true, null, sourceArchiveId, [new MigrationIndexValuePayload(sut.SourceFieldId, "INV-1", 0)], sut.SourceMaskId),
            dependencies: [rootSeq, maskSeq, aliceSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationVersion, versionId),
            SyncOperationKind.MigrationVersion, new SyncJournalTarget(DocumentId: invoiceId, VersionId: versionId),
            new MigrationVersionPayload(versionId, invoiceId, 1, DateOnly.FromDateTime(createdAt.UtcDateTime), createdAt,
                aliceId, null, sha, ".txt", null, "initial version", null), dependencies: [invoiceSeq, aliceSeq]);
        Add(entries, authoredAt, MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationAcl, $"{invoiceId:N}:{groupId}"),
            SyncOperationKind.MigrationAcl, new SyncJournalTarget(DocumentId: invoiceId),
            new MigrationAclPayload(invoiceId, null, groupId, null, true, true, false, false, false, false, false, false, false),
            dependencies: [invoiceSeq, groupSeq]);

        var repositoryName = $"Incremental target {Guid.NewGuid():N}";
        var batch = SignBatch(entries, sut.Certificate, sut.ExporterId, sourceArchiveId,
            targetId: null, MigrationTargetKind.NewRepository, repositoryName);
        using var service = _factory.CreateAuthedClient(await _factory.GetTokenAsync(sut.ClientId, sut.Secret));
        var sync = new OfflineSyncClient(ApiCore.Over(service));
        var (state, _) = await sync.CreateOrResumeAsync(batch, [new OfflineSyncBlobDeclaration(sha, bytes.Length)], CancellationToken.None);
        state = await sync.UploadMissingBlobsAsync(state, (_, _) => Task.FromResult<Stream?>(new MemoryStream(bytes)), CancellationToken.None);
        state = await sync.ApplyAsync(state, CancellationToken.None);
        Assert.Equal("completed", state.Status);
        var targets = await sync.ListTargetsAsync(CancellationToken.None);
        var target = Assert.Single(targets);
        sut.TargetId = target.Id;
        return (sourceArchiveId, state, repositoryName);
    }

    private async Task<Setup> SetupAsync()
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

        using var admin = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(await SeedAdminAsync(tenantId), "Migration-1234!"));
        using var signingKey = RSA.Create(2048);
        var certificate = SelfSignedCertificate("Incremental exporter", signingKey);
        var exporterId = await RegisterExporterAsync(admin, serviceAccountId, certificate.ExportCertificatePem(), "Incremental exporter");
        await SetMigrationPolicyAsync(admin, enabled: true);
        return new Setup(tenantId, clientId, secret, exporterId, certificate);
    }

    private static long Add<TPayload>(
        List<SyncJournalEntry> entries, DateTimeOffset authoredAt, Guid key, SyncOperationKind operation,
        SyncJournalTarget target, TPayload payload, SyncJournalBase? baseExpectations = null, IReadOnlyList<long>? dependencies = null)
        where TPayload : notnull
    {
        var entry = SyncJournal.Next(entries, key, operation, target, baseExpectations, payload, dependencies ?? [], authoredAt);
        entries.Add(entry);
        return entry.Sequence;
    }

    private static OfflineSignedBatch SignBatch(
        IReadOnlyList<SyncJournalEntry> entries, X509Certificate2 certificate, Guid exporterId,
        Guid sourceArchiveId, Guid? targetId, MigrationTargetKind? targetKind = null, string? targetName = null, Guid? targetFolder = null)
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
            MigrationTargetKind = targetKind,
            MigrationTargetName = targetName,
            MigrationTargetFolderId = targetFolder,
            CertificateThumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        var algorithm = OfflineSignature.AlgorithmFor(certificate);
        var signature = Convert.ToBase64String(OfflineSignature.Sign(certificate, algorithm, header.CanonicalBytes()));
        return new OfflineSignedBatch { Header = header, Algorithm = algorithm, Signature = signature, Entries = entries };
    }

    private static string Quote(Guid token) => $"\"{token}\"";

    private async Task<string> SeedAdminAsync(Guid tenantId)
    {
        var email = $"incremental-admin-{Guid.NewGuid():N}@example.test";
        await _factory.SeedUserAsync(tenantId, email, "Migration-1234!", "Incremental Admin",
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

    private sealed class Setup(Guid tenantId, string clientId, string secret, Guid exporterId, X509Certificate2 certificate)
    {
        public Guid TenantId { get; } = tenantId;
        public string ClientId { get; } = clientId;
        public string Secret { get; } = secret;
        public Guid ExporterId { get; } = exporterId;
        public X509Certificate2 Certificate { get; } = certificate;
        public Guid TargetId { get; set; }
        public string MaskName { get; } = $"Migrated invoice mask {Guid.NewGuid():N}";
        public Guid SourceMaskId { get; set; }
        public Guid SourceMaskVersionId { get; set; }
        public Guid SourceFieldId { get; set; }
        public Guid DescriptionFieldId { get; set; }
    }
}
