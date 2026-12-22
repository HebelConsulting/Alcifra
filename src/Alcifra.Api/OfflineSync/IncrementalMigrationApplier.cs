using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Documents;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.SourceExporters;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Applies the content and ACL operations of an incremental source-exporter batch (ADR 1242, slice 4):
/// provenance-preserving source creates and the full-ACL-set replacement. Existing-item edits, moves, renames,
/// index values, tags, annotation updates/deletes and deletions use the normal write-back operations and are
/// scoped by <see cref="SourceExporterScope"/> before they reach <see cref="OfflineSyncItemApplier"/>.
/// </summary>
public sealed class IncrementalMigrationApplier(
    AlcifraDbContext dbContext,
    RepositoryImportWriter writer,
    SourceExporterScope scope,
    IncrementalEntityApplier entities,
    OfflineSyncItemApplier normalApplier,
    SourceExporterAccessGrant accessGrant,
    IAuditRecorder audit,
    TimeProvider clock)
{
    private const string ExternalLinkSharerUnresolved = "MIGRATION_EXTERNAL_LINK_SHARER_UNRESOLVED";
    private const string ExternalLinkIdConflict = "MIGRATION_EXTERNAL_LINK_ID_CONFLICT";
    private const string ExternalLinkExpired = "MIGRATION_EXTERNAL_LINK_EXPIRED";

    /// <summary>Applies a normal write-back operation after proving its document(s) are inside the registered target.</summary>
    public async Task<OfflineSyncItemOutcome> ApplyNormalOperationAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, AuditOfflineOrigin origin,
        OfflineSyncBlobContext blobs, MigrationBatchContext context, OfflineSyncEtagContext etags, CancellationToken cancellationToken)
    {
        var decision = await CheckNormalOperationScopeAsync(entry, idMap, context, cancellationToken);
        if (!decision.Ok)
        {
            return Refused(decision.Code, decision.Detail);
        }

        using var granted = accessGrant.Begin();
        return await normalApplier.ApplyAsync(entry, idMap, origin, blobs, cancellationToken, etags);
    }

    private async Task<SourceExporterScopeDecision> CheckNormalOperationScopeAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        var target = entry.Target;
        var documentId = Map(target.DocumentId, idMap);
        if (entry.Operation is SyncOperationKind.NewFolder or SyncOperationKind.NewDocument)
        {
            return Map(target.ParentId, idMap) is { } parentId
                ? await scope.EnsureParentAsync(parentId, context, ct)
                : SourceExporterScopeDecision.Refuse("OFFLINE_SYNC_INVALID_ENTRY", "A new document needs its parent folder.");
        }

        if (documentId is { } docId)
        {
            var decision = await scope.EnsureDocumentAsync(docId, context, ct);
            if (!decision.Ok)
            {
                return decision;
            }
        }

        if (entry.Operation == SyncOperationKind.Move && TryPayload<MovePayload>(entry, out var move, out _))
        {
            if (Map(move.ParentId, idMap) is not { } newParentId)
            {
                return SourceExporterScopeDecision.Refuse("OFFLINE_SYNC_INVALID_ENTRY", "A move needs its target parent folder.");
            }

            var parentDecision = await scope.EnsureParentAsync(newParentId, context, ct);
            if (!parentDecision.Ok)
            {
                return parentDecision;
            }
        }

        if (entry.Operation == SyncOperationKind.ReferenceAdded && TryPayload<ReferencePayload>(entry, out var reference, out _))
        {
            if (Map(reference.TargetDocumentId, idMap) is { } targetDocId)
            {
                var targetDecision = await scope.EnsureDocumentAsync(targetDocId, context, ct);
                if (!targetDecision.Ok)
                {
                    return targetDecision;
                }
            }
        }

        return SourceExporterScopeDecision.Allow;
    }
    public async Task<OfflineSyncItemOutcome> ApplyMigrationOperationAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, AuditOfflineOrigin origin,
        OfflineSyncBlobContext blobs, MigrationBatchContext context, CancellationToken cancellationToken) =>
        entry.Operation switch
        {
            SyncOperationKind.MigrationSourceDocument => await SourceDocumentAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationSourceVersion => await SourceVersionAsync(entry, idMap, blobs, context, cancellationToken),
            SyncOperationKind.MigrationSourceAnnotation => await SourceAnnotationAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationSourceComment => await SourceCommentAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationSourceReference => await SourceReferenceAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationAclSet => await AclSetAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationSourceExternalLink => await SourceExternalLinkAsync(entry, idMap, origin, context, cancellationToken),
            SyncOperationKind.MigrationLabelUpdate or SyncOperationKind.MigrationUserUpdate
                or SyncOperationKind.MigrationServiceAccountUpdate or SyncOperationKind.MigrationGroupUpdate
                or SyncOperationKind.MigrationGroupMembershipChange or SyncOperationKind.MigrationMaskUpdate =>
                await entities.ApplyAsync(entry, idMap, context, cancellationToken),
            _ => Refused("MIGRATION_OPERATION_UNSUPPORTED", $"The operation '{entry.Operation}' is not an incremental migration operation."),
        };

    private async Task<OfflineSyncItemOutcome> SourceDocumentAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationSourceDocumentPayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (Map(payload.ParentDocumentId, idMap) is not { } parentId)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "A source document needs a mapped parent folder.");
        }

        var parentScope = await scope.EnsureParentAsync(parentId, context, ct);
        if (!parentScope.Ok)
        {
            return Refused(parentScope.Code, parentScope.Detail);
        }

        var name = (payload.Name ?? string.Empty).Trim();
        if (name.Length is 0 or > 500)
        {
            return Refused("MIGRATION_DOCUMENT_NAME_INVALID", "A document name must be between 1 and 500 characters.");
        }

        var maskVersionId = Map(payload.MaskVersionId, idMap);
        var maskId = Map(payload.MaskId, idMap);
        if (maskVersionId is { } mv && !await dbContext.MaskVersions.AnyAsync(v => v.Id == mv, ct))
        {
            return Refused("MIGRATION_MASK_NOT_FOUND", "The document's mask version was not found.");
        }

        var alreadyExists = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"])
            .AnyAsync(d => d.OriginTenantId == context.SourceArchiveId && d.OriginDocumentId == payload.SourceId, ct);
        if (alreadyExists)
        {
            return Refused("MIGRATION_ORIGIN_EXISTS", "A document with this source origin already exists in the target.");
        }

        var (createdByUserId, createdByServiceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var personalOwnerId = Map(payload.PersonalOfUserId, idMap);
        var doc = new ArchiveDocument(
            payload.SourceId, payload.ParentDocumentId, name, maskVersionId, payload.SensitivityLabel,
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt, payload.BreaksInheritance,
            payload.PersonalOfUserId, maskId);
        var placement = await writer.ResolvePlacementAsync(doc, parentId, context.TenantId, personalOwnerId, maskId, ct);
        if (placement.ExistingDocumentId is not null)
        {
            return Refused("MIGRATION_DOCUMENT_PLACEMENT_CONFLICT",
                "The source document maps onto an existing container rather than a new document.");
        }

        var uniqueName = await writer.UniqueChildNameAsync(placement.ParentId, name, ct);
        var newId = writer.CreateDocument(doc, context.TenantId, placement.ParentId, uniqueName,
            createdByUserId, createdByServiceAccountId, context.SourceArchiveId);
        await dbContext.SaveChangesAsync(ct);

        if (payload.IndexValues is { Count: > 0 } indexValues)
        {
            var mappedValues = indexValues.Select(v => new MigrationIndexValuePayload(
                Map(v.FieldDefinitionId, idMap) ?? v.FieldDefinitionId, v.Value, v.Ordinal)).ToList();
            var fieldMap = mappedValues.GroupBy(v => v.FieldDefinitionId)
                .ToDictionary(g => g.Key, g => g.Key);
            writer.AddFieldValues(newId,
                mappedValues.Select(v => new ArchiveIndexValue(payload.SourceId, v.FieldDefinitionId, v.Value, v.Ordinal)),
                fieldMap, context.TenantId);
            await dbContext.SaveChangesAsync(ct);
        }

        await writer.FinalizeDocumentAsync(newId, maskVersionId, maskId, payload.SensitivityLabel, null, ct);
        await dbContext.SaveChangesAsync(ct);
        await writer.EnqueueIndexAsync([newId], ct);

        var etag = await DocumentEtagAsync(newId, ct);
        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, newId, newId, etag,
            ResultJson: MigrationOperations.SerializeResult(
                new MigrationResultMap(newId, newId, new Dictionary<Guid, Guid> { [payload.SourceId] = newId })));
    }

    private async Task<OfflineSyncItemOutcome> SourceVersionAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, OfflineSyncBlobContext blobs,
        MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationSourceVersionPayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (Map(payload.DocumentId, idMap) is not { } documentId)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "A source version needs a mapped document.");
        }

        var documentScope = await scope.EnsureDocumentAsync(documentId, context, ct);
        if (!documentScope.Ok)
        {
            return Refused(documentScope.Code, documentScope.Detail);
        }

        var document = await dbContext.Documents.AsNoTracking().Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.CurrentVersionId, d.DeletedAt }).SingleOrDefaultAsync(ct);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        if (document.DeletedAt is not null)
        {
            return new OfflineSyncItemOutcome(OfflineSyncItemOutcomeKind.Conflicted, DocumentId: documentId,
                ResultCode: OfflineSyncItemApplier.ConflictCode, Detail: "The document is in the recycle bin.",
                Conflict: OfflineSyncConflictState.Document(documentId, document.Name, null, Guid.Empty, present: false));
        }

        var sha = NormalizeSha(payload.Sha256);
        if (sha.Length != 64 || !blobs.Declares(sha))
        {
            return Refused(OfflineSyncItemApplier.BlobNotDeclared, $"The batch declares no blob with SHA-256 '{payload.Sha256}'.");
        }

        var current = await CurrentVersion.ResolveAsync(
            dbContext.DocumentVersions.AsNoTracking(), documentId, document.CurrentVersionId, ct);
        var baseVersionId = Map(entry.Base?.VersionId, idMap);
        var baseSha = entry.Base?.Sha256;
        if (current is null)
        {
            if (baseVersionId is not null || !string.IsNullOrEmpty(baseSha))
            {
                return ConflictVersion(documentId, document.Name, null);
            }
        }
        else if (baseVersionId is null || string.IsNullOrEmpty(baseSha)
                 || current.Id != baseVersionId
                 || !string.Equals(current.Sha256Hash, baseSha, StringComparison.OrdinalIgnoreCase))
        {
            return ConflictVersion(documentId, document.Name, current);
        }

        var nextNumber = await DocumentVersionNumbers.NextAsync(dbContext, documentId, ct);
        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var extension = string.IsNullOrWhiteSpace(payload.FileExtension) ? string.Empty : payload.FileExtension.Trim();
        if (extension.Length > 0 && !extension.StartsWith('.'))
        {
            extension = "." + extension;
        }

        var version = new ArchiveVersion(
            payload.SourceVersionId, payload.DocumentId, null,
            payload.DocumentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            payload.FiledAt, payload.CreatedByUserId, payload.CreatedByServiceAccountId,
            sha, extension, payload.OcrLanguages, payload.Comment, sha,
            payload.DocumentTime?.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
        var (versionId, _) = await writer.AddVersionFromStagedAsync(
            version, documentId, context.TenantId, blobs.StagingKey(sha), userId, serviceAccountId, nextNumber, ct);
        await dbContext.SaveChangesAsync(ct);
        await writer.FlushSearchableJobsAsync(context.TenantId, ct);
        await writer.EnqueueIndexAsync([documentId], ct);
        await writer.AdjustQuotaAsync(context.TenantId, ct);

        var etag = await DocumentEtagAsync(documentId, ct);
        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, documentId, versionId, etag,
            ResultJson: MigrationOperations.SerializeResult(
                new MigrationResultMap(documentId, versionId, new Dictionary<Guid, Guid> { [payload.SourceVersionId] = versionId })));
    }

    private async Task<OfflineSyncItemOutcome> SourceAnnotationAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationSourceAnnotationPayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (Map(payload.DocumentId, idMap) is not { } documentId || Map(payload.DocumentVersionId, idMap) is not { } versionId)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The annotation references an unmapped document or version.");
        }

        var scopeResult = await scope.EnsureDocumentAsync(documentId, context, ct);
        if (!scopeResult.Ok)
        {
            return Refused(scopeResult.Code, scopeResult.Detail);
        }

        if (!await dbContext.DocumentVersions.AnyAsync(v => v.Id == versionId && v.DocumentId == documentId, ct))
        {
            return Refused("DOCUMENT_VERSION_NOT_FOUND", "The annotation's document version was not found.");
        }

        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var annotation = new ArchiveAnnotation(
            payload.SourceAnnotationId, payload.DocumentId, payload.DocumentVersionId, payload.PageIndex, payload.Kind,
            payload.PositionX, payload.PositionY, payload.Width, payload.Height, payload.Points,
            payload.Text, payload.Color, payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt);
        var newId = writer.AddAnnotation(annotation, documentId, versionId, context.TenantId, userId, serviceAccountId);
        await dbContext.SaveChangesAsync(ct);

        var etag = await DocumentEtagAsync(documentId, ct);
        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, documentId, newId, etag,
            ResultJson: MigrationOperations.SerializeResult(
                new MigrationResultMap(documentId, newId, new Dictionary<Guid, Guid> { [payload.SourceAnnotationId] = newId })));
    }

    private async Task<OfflineSyncItemOutcome> SourceCommentAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationSourceCommentPayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (Map(payload.DocumentId, idMap) is not { } documentId)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The comment references an unmapped document.");
        }

        var scopeResult = await scope.EnsureDocumentAsync(documentId, context, ct);
        if (!scopeResult.Ok)
        {
            return Refused(scopeResult.Code, scopeResult.Detail);
        }

        var parentMessageId = Map(payload.ParentMessageId, idMap);
        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var message = new ArchiveChatMessage(
            payload.SourceCommentId, payload.DocumentId, payload.ParentMessageId, payload.Body,
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt);
        var newId = writer.AddChatMessage(message, documentId, parentMessageId, context.TenantId, userId, serviceAccountId,
            mentionUserLookup: id => idMap.TryGetValue(id, out var mapped) ? mapped : null);
        await dbContext.SaveChangesAsync(ct);

        var etag = await DocumentEtagAsync(documentId, ct);
        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, documentId, newId, etag,
            ResultJson: MigrationOperations.SerializeResult(
                new MigrationResultMap(documentId, newId, new Dictionary<Guid, Guid> { [payload.SourceCommentId] = newId })));
    }

    private async Task<OfflineSyncItemOutcome> SourceReferenceAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationSourceReferencePayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (Map(payload.ParentFolderId, idMap) is not { } parentFolderId || Map(payload.TargetDocumentId, idMap) is not { } targetDocumentId)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The reference references an unmapped folder or target document.");
        }

        var parentScope = await scope.EnsureDocumentAsync(parentFolderId, context, ct);
        if (!parentScope.Ok)
        {
            return Refused(parentScope.Code, parentScope.Detail);
        }

        var targetScope = await scope.EnsureDocumentAsync(targetDocumentId, context, ct);
        if (!targetScope.Ok)
        {
            return Refused(targetScope.Code, targetScope.Detail);
        }

        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var reference = new ArchiveReference(
            payload.SourceReferenceId, payload.ParentFolderId, payload.TargetDocumentId,
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt);
        var newId = writer.AddReference(reference, parentFolderId, targetDocumentId, context.TenantId, userId, serviceAccountId);
        await dbContext.SaveChangesAsync(ct);

        var etag = await DocumentEtagAsync(parentFolderId, ct);
        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, parentFolderId, newId, etag,
            ResultJson: MigrationOperations.SerializeResult(
                new MigrationResultMap(parentFolderId, newId, new Dictionary<Guid, Guid> { [payload.SourceReferenceId] = newId })));
    }

    private async Task<OfflineSyncItemOutcome> SourceExternalLinkAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, AuditOfflineOrigin origin,
        MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationSourceExternalLinkPayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (payload.SourceLinkId == Guid.Empty)
        {
            return Refused("MIGRATION_INVALID_ENTRY", "An external link needs a non-empty source link id.");
        }

        if (Map(payload.DocumentId, idMap) is not { } documentId || documentId == Guid.Empty)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The external link references an unmapped document.");
        }

        var scopeResult = await scope.EnsureDocumentAsync(documentId, context, ct);
        if (!scopeResult.Ok)
        {
            return Refused(scopeResult.Code, scopeResult.Detail);
        }

        var document = await dbContext.Documents.AsNoTracking().Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.DeletedAt }).SingleOrDefaultAsync(ct);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        if (document.DeletedAt is not null)
        {
            return Refused("MIGRATION_EXTERNAL_LINK_DOCUMENT_DELETED", "The shared document is in the recycle bin.");
        }

        if (!await dbContext.DocumentVersions.AnyAsync(v => v.DocumentId == documentId, ct))
        {
            return Refused("CANNOT_SHARE_FOLDER", "Only a document can be shared with an external link; a folder has no content to serve.");
        }

        // The deterministic source link id makes a retry idempotent even if the ledger was not consulted: a link
        // created for the same tenant and document is returned as applied instead of inserting a duplicate.
        var existing = await dbContext.ExternalLinks.IgnoreQueryFilters(["TenantFilter"])
            .SingleOrDefaultAsync(l => l.Id == payload.SourceLinkId, ct);
        if (existing is not null)
        {
            return existing.TenantId == context.TenantId && existing.DocumentId == documentId
                ? AppliedExternalLink(documentId, existing.Id, payload.SourceLinkId)
                : Refused(ExternalLinkIdConflict, "An external link with this source link id already exists for a different target.");
        }

        var tenant = await dbContext.Tenants.IgnoreQueryFilters(["TenantFilter"])
            .Where(t => t.Id == context.TenantId)
            .Select(t => new { t.AllowExternalLinks, t.ExternalLinkMaxDays })
            .SingleOrDefaultAsync(ct);
        if (tenant is not { AllowExternalLinks: true })
        {
            return Refused("EXTERNAL_LINKS_DISABLED", "External links are switched off for this tenant.");
        }

        if (await ResolveExternalLinkSharerAsync(payload, context, ct) is not { } sharerUserId)
        {
            var sharer = !string.IsNullOrWhiteSpace(payload.SharerName)
                ? payload.SharerName
                : !string.IsNullOrWhiteSpace(payload.SharerEmail) ? payload.SharerEmail : "(unknown)";
            return Refused(ExternalLinkSharerUnresolved,
                $"The source sharer '{sharer}' is not a user of this tenant; resolve the user and retry.");
        }

        var now = clock.GetUtcNow();
        if (tenant.ExternalLinkMaxDays <= 0)
        {
            return Refused(ExternalLinkExpired, "The tenant's external link maximum lifetime allows no future expiry.");
        }

        var cap = now.AddDays(tenant.ExternalLinkMaxDays);
        DateTimeOffset expiresAt;
        if (payload.ExpiresAt is { } sourceExpiresAt)
        {
            if (sourceExpiresAt <= now)
            {
                return Refused(ExternalLinkExpired, "The source sharing link has already expired.");
            }

            expiresAt = sourceExpiresAt < cap ? sourceExpiresAt : cap;
        }
        else
        {
            expiresAt = cap;
        }

        if (expiresAt <= now)
        {
            return Refused(ExternalLinkExpired, "An external link must expire in the future.");
        }

        var link = new ExternalLink
        {
            Id = payload.SourceLinkId,
            TenantId = context.TenantId,
            DocumentId = documentId,
            Token = ExternalLinkToken.Create(),
            ExpiresAt = expiresAt,
            MaxAccesses = null,
            AccessCount = 0,
            CreatedByUserId = sharerUserId,
            CreatedAt = now,
            ConcurrencyToken = Guid.NewGuid(),
        };
        dbContext.ExternalLinks.Add(link);
        await dbContext.SaveChangesAsync(ct);

        // The link id and source link id identify the share; the token is never recorded in an audit log that is
        // exported and streamed to a SIEM (ADR 0546).
        await audit.RecordAsync(
            AuditActions.ExternalLinkCreated, "Document", documentId, document.Name,
            $"External link {link.Id} created from source link {payload.SourceLinkId} by source exporter "
            + $"{context.SourceSystem} (batch {context.BatchId}), expires {expiresAt:u}, unlimited accesses",
            cancellationToken: ct, offlineOrigin: origin);

        return AppliedExternalLink(documentId, link.Id, payload.SourceLinkId);
    }

    private async Task<Guid?> ResolveExternalLinkSharerAsync(
        MigrationSourceExternalLinkPayload payload, MigrationBatchContext context, CancellationToken ct)
    {
        if (payload.SharerSourceId is { } sourceSharerId && sourceSharerId != Guid.Empty && context.SourceArchiveId != Guid.Empty)
        {
            var linkedUserId = await dbContext.SourceExporterEntityLinks.AsNoTracking()
                .Where(l => l.TenantId == context.TenantId
                    && l.SourceExporterId == context.SourceExporterId
                    && l.SourceArchiveId == context.SourceArchiveId
                    && l.Kind == SourceExporterEntityKind.User
                    && l.SourceEntityId == sourceSharerId)
                .Select(l => (Guid?)l.TargetEntityId)
                .FirstOrDefaultAsync(ct);
            if (linkedUserId is { } linked && await dbContext.Users.AnyAsync(u => u.Id == linked, ct))
            {
                return linked;
            }
        }

        if (!string.IsNullOrWhiteSpace(payload.SharerEmail))
        {
            var resolved = await dbContext.UserNamedByAsync(payload.SharerEmail.Trim(), ct);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        return null;
    }

    private static OfflineSyncItemOutcome AppliedExternalLink(Guid documentId, Guid linkId, Guid sourceLinkId) =>
        new(OfflineSyncItemOutcomeKind.Applied, documentId, linkId, null,
            ResultJson: MigrationOperations.SerializeResult(
                new MigrationResultMap(documentId, linkId, new Dictionary<Guid, Guid> { [sourceLinkId] = linkId })));

    private async Task<OfflineSyncItemOutcome> AclSetAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationAclSetPayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (Map(payload.DocumentId, idMap) is not { } documentId)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The ACL set references an unmapped document.");
        }

        var scopeResult = await scope.EnsureDocumentAsync(documentId, context, ct);
        if (!scopeResult.Ok)
        {
            return Refused(scopeResult.Code, scopeResult.Detail);
        }

        var doc = await dbContext.Documents.AsNoTracking().Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.BreaksInheritance, d.ConcurrencyToken }).SingleOrDefaultAsync(ct);
        if (doc is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        var currentRows = await dbContext.AclEntries.AsNoTracking().Where(a => a.DocumentId == documentId).ToListAsync(ct);
        var currentGrants = currentRows.Select(ToGrant).ToList();
        var desiredGrants = payload.Grants.Select(g => new MigrationAclGrantPayload(
            Map(g.UserId, idMap), Map(g.GroupId, idMap), Map(g.ServiceAccountId, idMap),
            g.CanSee, g.CanReadContent, g.CanEditContent, g.CanEditIndexData,
            g.CanDelete, g.CanCreateSubItems, g.CanMove, g.CanManagePermissions, g.CanAnnotate)).ToList();
        var currentFp = OfflineSyncFingerprint.AclSet(doc.BreaksInheritance, currentGrants);
        var desiredFp = OfflineSyncFingerprint.AclSet(payload.BreaksInheritance, desiredGrants);
        if (entry.Base?.ItemFingerprint is not { Length: > 0 } baseFp)
        {
            return Refused(OfflineSyncItemApplier.BaseStateRequired, "An ACL set needs its base fingerprint.");
        }

        if (string.Equals(currentFp, desiredFp, StringComparison.Ordinal))
        {
            return AppliedAcl(documentId, doc.ConcurrencyToken.ToString(), desiredFp);
        }

        if (!string.Equals(currentFp, baseFp, StringComparison.Ordinal))
        {
            return Conflict("acl", documentId, currentFp, $"\"{doc.ConcurrencyToken}\"",
                "The document ACL changed on the server since the base.");
        }

        if (await ValidatePrincipalsAsync(desiredGrants, context.TenantId, ct) is { } missing)
        {
            return Refused("MIGRATION_PRINCIPAL_NOT_FOUND", missing);
        }

        dbContext.AclEntries.RemoveRange(await dbContext.AclEntries.Where(a => a.DocumentId == documentId).ToListAsync(ct));
        var now = DateTimeOffset.UtcNow;
        foreach (var grant in desiredGrants)
        {
            dbContext.AclEntries.Add(new AclEntry
            {
                Id = Guid.NewGuid(),
                TenantId = context.TenantId,
                DocumentId = documentId,
                UserId = grant.UserId,
                GroupId = grant.GroupId,
                ServiceAccountId = grant.ServiceAccountId,
                CanSee = grant.CanSee,
                CanReadContent = grant.CanReadContent,
                CanEditContent = grant.CanEditContent,
                CanEditIndexData = grant.CanEditIndexData,
                CanDelete = grant.CanDelete,
                CanCreateSubItems = grant.CanCreateSubItems,
                CanMove = grant.CanMove,
                CanManagePermissions = grant.CanManagePermissions,
                CanAnnotate = grant.CanAnnotate,
                CreatedAt = now,
                ConcurrencyToken = Guid.NewGuid(),
            });
        }

        var trackedDoc = await dbContext.Documents.SingleAsync(d => d.Id == documentId, ct);
        trackedDoc.BreaksInheritance = payload.BreaksInheritance;
        await dbContext.SaveChangesAsync(ct);

        var etag = await DocumentEtagAsync(documentId, ct);
        return AppliedAcl(documentId, etag, desiredFp);
    }

    private async Task<string?> ValidatePrincipalsAsync(
        IReadOnlyList<MigrationAclGrantPayload> grants, Guid tenantId, CancellationToken ct)
    {
        var userIds = grants.Where(g => g.UserId is not null).Select(g => g.UserId!.Value).Distinct().ToList();
        var groupIds = grants.Where(g => g.GroupId is not null).Select(g => g.GroupId!.Value).Distinct().ToList();
        var serviceIds = grants.Where(g => g.ServiceAccountId is not null).Select(g => g.ServiceAccountId!.Value).Distinct().ToList();
        if (userIds.Count > 0 && await dbContext.Users.CountAsync(u => userIds.Contains(u.Id), ct) != userIds.Count)
        {
            return "An ACL grant references a user that does not exist in this tenant.";
        }

        if (groupIds.Count > 0 && await dbContext.Groups.CountAsync(g => groupIds.Contains(g.Id), ct) != groupIds.Count)
        {
            return "An ACL grant references a group that does not exist in this tenant.";
        }

        if (serviceIds.Count > 0 && await dbContext.ServiceAccounts.CountAsync(s => serviceIds.Contains(s.Id), ct) != serviceIds.Count)
        {
            return "An ACL grant references a service account that does not exist in this tenant.";
        }

        return null;
    }

    private static OfflineSyncItemOutcome AppliedAcl(Guid documentId, string? etag, string fingerprint) =>
        new(OfflineSyncItemOutcomeKind.Applied, DocumentId: documentId, Etag: etag,
            ResultJson: MigrationOperations.SerializeResult(new MigrationResultMap(documentId, documentId, null, fingerprint)));

    private static MigrationAclGrantPayload ToGrant(AclEntry a) => new(
        a.UserId, a.GroupId, a.ServiceAccountId,
        a.CanSee, a.CanReadContent, a.CanEditContent, a.CanEditIndexData,
        a.CanDelete, a.CanCreateSubItems, a.CanMove, a.CanManagePermissions, a.CanAnnotate);

    private async Task<string?> DocumentEtagAsync(Guid documentId, CancellationToken ct) =>
        (await dbContext.Documents.AsNoTracking().Where(d => d.Id == documentId)
            .Select(d => (Guid?)d.ConcurrencyToken).SingleOrDefaultAsync(ct))?.ToString();

    private static OfflineSyncItemOutcome ConflictVersion(Guid documentId, string name, DocumentVersion? current) =>
        new(OfflineSyncItemOutcomeKind.Conflicted, DocumentId: documentId, Etag: null,
            ResultCode: OfflineSyncItemApplier.ConflictCode,
            Detail: "The document's current version changed on the server since the base.",
            Conflict: OfflineSyncConflictState.Version(documentId, name, current));

    private static OfflineSyncItemOutcome Conflict(
        string kind, Guid entityId, string currentFp, string? documentEtag, string detail) =>
        new(OfflineSyncItemOutcomeKind.Conflicted, DocumentId: entityId, Etag: documentEtag?.Trim('"'),
            ResultCode: OfflineSyncItemApplier.ConflictCode, Detail: detail,
            Conflict: new OfflineSyncConflict
            {
                Kind = kind,
                EntityId = entityId,
                DocumentEtag = documentEtag,
                CurrentFingerprint = currentFp,
                Present = true,
            });

    private static (Guid? UserId, Guid? ServiceAccountId) ResolveCreator(
        Guid? sourceUserId, Guid? sourceServiceAccountId, IReadOnlyDictionary<Guid, Guid> idMap, Guid fallbackServiceAccountId)
    {
        var userId = Map(sourceUserId, idMap);
        if (userId is not null || sourceUserId is not null)
        {
            return (userId, null);
        }

        var serviceId = Map(sourceServiceAccountId, idMap);
        if (serviceId is not null || sourceServiceAccountId is not null)
        {
            return (null, serviceId);
        }

        return (null, fallbackServiceAccountId == Guid.Empty ? null : fallbackServiceAccountId);
    }

    private static string NormalizeSha(string? sha256) => (sha256 ?? string.Empty).Trim().ToLowerInvariant();

    private static Guid? Map(Guid? id, IReadOnlyDictionary<Guid, Guid> idMap) =>
        id is { } value && idMap.TryGetValue(value, out var mapped) ? mapped : id;

    private static OfflineSyncItemOutcome Refused(string code, string detail) =>
        new(OfflineSyncItemOutcomeKind.Refused, ResultCode: code, Detail: detail);

    private static bool TryPayload<T>(SyncJournalEntry entry, out T payload, out OfflineSyncItemOutcome? failure)
    {
        try
        {
            payload = SyncJournal.PayloadOf<T>(entry);
            failure = null;
            return true;
        }
        catch (SyncException exception)
        {
            payload = default!;
            failure = Refused("MIGRATION_INVALID_ENTRY", exception.Message);
            return false;
        }
    }
}
