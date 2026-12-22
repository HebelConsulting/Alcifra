using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.SourceExporters;
using Alcifra.Infrastructure.Persistence;

using DomainMigrationTargetKind = Alcifra.Domain.OfflineSync.MigrationTargetKind;

namespace Alcifra.Api.OfflineSync;

/// <summary>The signed target and identity of one migration batch, passed to every entry apply.</summary>
public sealed record MigrationBatchContext(
    Guid TenantId,
    Guid BatchId,
    Guid SourceExporterId,
    string SourceSystem,
    DomainMigrationTargetKind? TargetKind,
    Guid? TargetFolderId,
    string? TargetName,
    Guid ServiceAccountId,
    Guid SourceArchiveId = default,
    bool IsIncremental = false,
    Guid? SourceExporterTargetId = null,
    Guid? TargetRootDocumentId = null);

/// <summary>
/// Applies one granular source-exporter migration entry (ADR 1231, slice 3) through the repository-import domain
/// logic (<see cref="RepositoryImportWriter"/>, <see cref="ArchiveIdentityMapper"/> and <see cref="RepositoryImporter"/>'s
/// semantics) — never a second importer. One call runs inside the caller's per-entry transaction; the returned
/// <see cref="OfflineSyncItemOutcome.ResultJson"/> carries the source-id → target-id mapping the next entries and a
/// resumed apply need.
/// </summary>
public sealed class MigrationOperationApplier(
    AlcifraDbContext dbContext,
    RepositoryImportWriter writer)
{
    private readonly ArchiveIdentityMapper _identities = new(dbContext);

    public async Task<OfflineSyncItemOutcome> ApplyAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, AuditOfflineOrigin origin,
        OfflineSyncBlobContext blobs, MigrationBatchContext context, CancellationToken cancellationToken)
    {
        _ = origin;
        return entry.Operation switch
        {
            SyncOperationKind.MigrationLabel => await LabelAsync(entry, context, cancellationToken),
            SyncOperationKind.MigrationMask => await MaskAsync(entry, context, cancellationToken),
            SyncOperationKind.MigrationUser => await UserAsync(entry, context, cancellationToken),
            SyncOperationKind.MigrationServiceAccount => await ServiceAccountAsync(entry, context, cancellationToken),
            SyncOperationKind.MigrationGroup => await GroupAsync(entry, context, cancellationToken),
            SyncOperationKind.MigrationGroupMembership => await GroupMembershipAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationDocument => await DocumentAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationVersion => await VersionAsync(entry, idMap, blobs, context, cancellationToken),
            SyncOperationKind.MigrationComment => await CommentAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationAnnotation => await AnnotationAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationReference => await ReferenceAsync(entry, idMap, context, cancellationToken),
            SyncOperationKind.MigrationAcl => await AclAsync(entry, idMap, context, cancellationToken),
            _ => Refused("MIGRATION_OPERATION_UNSUPPORTED", $"The operation '{entry.Operation}' is not a migration operation."),
        };
    }

    private async Task<OfflineSyncItemOutcome> LabelAsync(SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationLabelPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        var (id, created) = await _identities.EnsureLabelWithStateAsync(
            new ArchiveLabel(payload.Name, payload.Rank, payload.Color, payload.Watermark), context.TenantId, ct);
        if (created)
        {
            await RecordLinkAsync(context, SourceExporterEntityKind.Label, payloadId: Guid.Empty, sourceKey: payload.Name, id, ct);
        }

        await dbContext.SaveChangesAsync(ct);
        var label = await dbContext.SensitivityLabelDefinitions.AsNoTracking().SingleAsync(l => l.Id == id, ct);
        var fingerprint = OfflineSyncFingerprint.Label(label.Name, label.Rank, label.Color, label.Watermark, label.RetiredAt is not null);
        return Applied(null, id, new Dictionary<Guid, Guid>(), fingerprint: fingerprint, owned: created);
    }

    // Labels have no Guid id in the initial migration payload (they are matched by name); a deterministic Guid
    // derived from the source archive namespace and name keeps the link table's source id unique per label.
    private Task RecordLinkAsync(
        MigrationBatchContext context, SourceExporterEntityKind kind, Guid payloadId, string sourceKey, Guid targetId, CancellationToken ct) =>
        RecordLinkCoreAsync(context, kind, payloadId == Guid.Empty ? MigrationOperations.IdempotencyKey(SyncOperationKind.MigrationLabel, sourceKey) : payloadId, targetId, ct);

    private async Task RecordLinkCoreAsync(
        MigrationBatchContext context, SourceExporterEntityKind kind, Guid sourceEntityId, Guid targetEntityId, CancellationToken ct)
    {
        if (context.SourceArchiveId == Guid.Empty)
        {
            return;
        }

        var exists = await dbContext.SourceExporterEntityLinks.AnyAsync(
            l => l.TenantId == context.TenantId && l.SourceExporterId == context.SourceExporterId
                && l.SourceArchiveId == context.SourceArchiveId && l.Kind == kind && l.SourceEntityId == sourceEntityId, ct);
        if (exists)
        {
            return;
        }

        dbContext.SourceExporterEntityLinks.Add(new SourceExporterEntityLink
        {
            Id = Guid.NewGuid(),
            TenantId = context.TenantId,
            SourceExporterId = context.SourceExporterId,
            SourceArchiveId = context.SourceArchiveId,
            Kind = kind,
            SourceEntityId = sourceEntityId,
            TargetEntityId = targetEntityId,
            CreatedAt = DateTimeOffset.UtcNow,
            ConcurrencyToken = Guid.NewGuid(),
        });
    }

    private async Task<OfflineSyncItemOutcome> MaskAsync(SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationMaskPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        var mask = new ArchiveMask(
            payload.MaskId,
            payload.WellKnown,
            new ArchiveMaskVersion(
                payload.Version.MaskVersionId, payload.Version.Name, payload.Version.VersionNumber,
                payload.Version.ReviewSlaDays, payload.Version.RetentionYears, payload.Version.DefaultSensitivityLabel),
            [.. payload.Fields.Select(f => new ArchiveField(
                f.FieldDefinitionId, f.Name, f.DataType, f.IsRequired, f.IsList, f.FormatPattern,
                f.MaxTextLength, f.MinValue, f.MaxValue))]);
        var mapping = await _identities.EnsureMaskAsync(mask, context.TenantId, labelMap: null, takenNames: null, ct);
        if (mapping is null)
        {
            return Refused("MIGRATION_MASK_UNRESOLVED", $"The well-known mask {payload.MaskId} is not present in this tenant.");
        }

        if (mapping.Created)
        {
            await RecordLinkCoreAsync(context, SourceExporterEntityKind.Mask, payload.MaskId, mapping.MaskId, ct);
            await RecordLinkCoreAsync(context, SourceExporterEntityKind.MaskVersion, payload.Version.MaskVersionId, mapping.MaskVersionId, ct);
            foreach (var (sourceFieldId, targetFieldId) in mapping.Fields)
            {
                await RecordLinkCoreAsync(context, SourceExporterEntityKind.FieldDefinition, sourceFieldId, targetFieldId, ct);
            }
        }

        await dbContext.SaveChangesAsync(ct);
        var ids = new Dictionary<Guid, Guid>
        {
            [payload.MaskId] = mapping.MaskId,
            [payload.Version.MaskVersionId] = mapping.MaskVersionId,
        };
        foreach (var (sourceFieldId, targetFieldId) in mapping.Fields)
        {
            ids[sourceFieldId] = targetFieldId;
        }

        var fingerprint = await MaskFingerprintAsync(mapping.MaskVersionId, ct);
        return Applied(null, mapping.MaskVersionId, ids, fingerprint: fingerprint, owned: mapping.Created);
    }

    private async Task<OfflineSyncItemOutcome> UserAsync(SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationUserPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        var (id, created) = await _identities.EnsureUserWithStateAsync(
            new ArchiveUser(payload.Id, payload.Email, payload.DisplayName, payload.IsActive, payload.ClearanceRank),
            context.TenantId, includePermissions: true, ct);
        if (created)
        {
            await RecordLinkCoreAsync(context, SourceExporterEntityKind.User, payload.Id, id, ct);
        }

        await dbContext.SaveChangesAsync(ct);
        var user = await dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == id, ct);
        var fingerprint = OfflineSyncFingerprint.User(user.Email, user.DisplayName, user.IsActive, user.ClearanceRank);
        return Applied(null, id, new Dictionary<Guid, Guid> { [payload.Id] = id }, fingerprint: fingerprint, owned: created);
    }

    private async Task<OfflineSyncItemOutcome> ServiceAccountAsync(SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationServiceAccountPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        var (id, created) = await _identities.EnsureServiceAccountWithStateAsync(
            new ArchiveServiceAccount(payload.Id, payload.Name, payload.IsActive, payload.ClearanceRank),
            context.TenantId, includePermissions: true, ct);
        if (created)
        {
            await RecordLinkCoreAsync(context, SourceExporterEntityKind.ServiceAccount, payload.Id, id, ct);
        }

        await dbContext.SaveChangesAsync(ct);
        var account = await dbContext.ServiceAccounts.AsNoTracking().SingleAsync(s => s.Id == id, ct);
        var fingerprint = OfflineSyncFingerprint.ServiceAccount(account.Name, account.IsActive, account.ClearanceRank);
        return Applied(null, id, new Dictionary<Guid, Guid> { [payload.Id] = id }, fingerprint: fingerprint, owned: created);
    }

    private async Task<OfflineSyncItemOutcome> GroupAsync(SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationGroupPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        var (id, created) = await _identities.EnsureGroupWithStateAsync(
            new ArchiveGroup(payload.Id, payload.Name, payload.ClearanceRank), context.TenantId, ct);
        if (created)
        {
            await RecordLinkCoreAsync(context, SourceExporterEntityKind.Group, payload.Id, id, ct);
        }

        await dbContext.SaveChangesAsync(ct);
        var group = await dbContext.Groups.AsNoTracking().SingleAsync(g => g.Id == id, ct);
        var fingerprint = OfflineSyncFingerprint.Group(group.Name, group.ClearanceRank);
        return Applied(null, id, new Dictionary<Guid, Guid> { [payload.Id] = id }, fingerprint: fingerprint, owned: created);
    }

    private async Task<OfflineSyncItemOutcome> GroupMembershipAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationGroupMembershipPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        if (!idMap.TryGetValue(payload.GroupId, out var groupId) || !idMap.TryGetValue(payload.UserId, out var userId))
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The group membership references an unmapped group or user.");
        }

        await writer.AddGroupMembershipAsync(groupId, userId, context.TenantId, ct);
        await dbContext.SaveChangesAsync(ct);
        return Applied(null, null, new Dictionary<Guid, Guid>());
    }

    private async Task<OfflineSyncItemOutcome> DocumentAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationDocumentPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        Guid? personalOwnerUserId = null;
        if (payload.PersonalOfUserId is { } sourceOwner)
        {
            if (!idMap.TryGetValue(sourceOwner, out var ownerId))
            {
                return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The personal-space document references an unmapped user.");
            }

            personalOwnerUserId = ownerId;
        }

        Guid? mappedMaskVersionId = null;
        if (payload.MaskVersionId is { } sourceMaskVersionId)
        {
            if (!idMap.TryGetValue(sourceMaskVersionId, out var maskVersionId))
            {
                return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The document references an unmapped mask version.");
            }

            mappedMaskVersionId = maskVersionId;
        }

        Guid? parentTargetId = null;
        if (payload.ParentId is { } sourceParentId)
        {
            if (!idMap.TryGetValue(sourceParentId, out var mappedParentId))
            {
                return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The document references an unmapped parent document.");
            }

            parentTargetId = mappedParentId;
        }
        else if (context.TargetKind == DomainMigrationTargetKind.ExistingFolder)
        {
            parentTargetId = context.TargetFolderId;
        }

        var doc = new ArchiveDocument(
            payload.Id, payload.ParentId, payload.Name, payload.MaskVersionId, payload.SensitivityLabel,
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt, payload.BreaksInheritance,
            payload.PersonalOfUserId, payload.MaskId);
        var placement = await writer.ResolvePlacementAsync(doc, parentTargetId, context.TenantId, personalOwnerUserId, payload.MaskId, ct);
        if (placement.ExistingDocumentId is { } existingId)
        {
            await ApplyDocumentIndexDataAsync(existingId, payload, idMap, context.TenantId, ct);
            await dbContext.SaveChangesAsync(ct);
            await writer.FinalizeDocumentAsync(existingId, mappedMaskVersionId, payload.MaskId, payload.SensitivityLabel, null, ct);
            await dbContext.SaveChangesAsync(ct);
            await writer.EnqueueIndexAsync([existingId], ct);
            return Applied(existingId, existingId, new Dictionary<Guid, Guid> { [payload.Id] = existingId },
                etag: await DocumentEtagAsync(existingId, ct));
        }

        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var desiredName = payload.ParentId is null
            && context.TargetKind == DomainMigrationTargetKind.NewRepository
            && !string.IsNullOrWhiteSpace(context.TargetName)
                ? context.TargetName!.Trim()
                : payload.Name;
        var name = await writer.UniqueChildNameAsync(placement.ParentId, desiredName, ct);
        var originTenantId = context.SourceArchiveId != Guid.Empty ? context.SourceArchiveId : payload.OriginTenantId;
        var newId = writer.CreateDocument(doc, context.TenantId, placement.ParentId, name, userId, serviceAccountId, originTenantId);
        await dbContext.SaveChangesAsync(ct);
        await ApplyDocumentIndexDataAsync(newId, payload, idMap, context.TenantId, ct);
        await dbContext.SaveChangesAsync(ct);
        await writer.FinalizeDocumentAsync(newId, mappedMaskVersionId, payload.MaskId, payload.SensitivityLabel, null, ct);
        await dbContext.SaveChangesAsync(ct);
        await writer.EnqueueIndexAsync([newId], ct);
        return Applied(newId, newId, new Dictionary<Guid, Guid> { [payload.Id] = newId },
            etag: await DocumentEtagAsync(newId, ct));
    }

    private async Task ApplyDocumentIndexDataAsync(
        Guid documentId, MigrationDocumentPayload payload, IReadOnlyDictionary<Guid, Guid> idMap, Guid tenantId, CancellationToken ct)
    {
        if (payload.IndexValues is not { Count: > 0 } values)
        {
            return;
        }

        writer.AddFieldValues(
            documentId,
            values.Select(v => new ArchiveIndexValue(payload.Id, v.FieldDefinitionId, v.Value, v.Ordinal)),
            idMap, tenantId);
        _ = ct;
    }

    private async Task<OfflineSyncItemOutcome> VersionAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, OfflineSyncBlobContext blobs,
        MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationVersionPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        if (!idMap.TryGetValue(payload.DocumentId, out var documentId))
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The version references an unmapped document.");
        }

        var sha = payload.Sha256.Trim().ToLowerInvariant();
        if (!blobs.Declares(sha))
        {
            return Refused(OfflineSyncItemApplier.BlobNotDeclared, $"The blob '{sha}' was not declared by this migration batch.");
        }

        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var version = new ArchiveVersion(
            payload.Id, payload.DocumentId, payload.VersionNumber,
            payload.DocumentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            payload.FiledAt, payload.CreatedByUserId, payload.CreatedByServiceAccountId,
            sha, payload.FileExtension, payload.OcrLanguages, payload.Comment, sha,
            payload.DocumentTime?.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
        var (versionId, _) = await writer.AddVersionFromStagedAsync(
            version, documentId, context.TenantId, blobs.StagingKey(sha), userId, serviceAccountId,
            versionNumberOverride: null, ct);
        await dbContext.SaveChangesAsync(ct);
        await writer.FlushSearchableJobsAsync(context.TenantId, ct);
        await writer.EnqueueIndexAsync([documentId], ct);
        await writer.AdjustQuotaAsync(context.TenantId, ct);
        return Applied(documentId, versionId, new Dictionary<Guid, Guid> { [payload.Id] = versionId },
            etag: await DocumentEtagAsync(documentId, ct));
    }

    private async Task<OfflineSyncItemOutcome> CommentAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationCommentPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        if (!idMap.TryGetValue(payload.DocumentId, out var documentId))
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The comment references an unmapped document.");
        }

        Guid? parentMessageId = null;
        if (payload.ParentMessageId is { } sourceParent)
        {
            if (!idMap.TryGetValue(sourceParent, out var mappedParent))
            {
                return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The comment references an unmapped parent comment.");
            }

            parentMessageId = mappedParent;
        }

        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var message = new ArchiveChatMessage(
            payload.Id, payload.DocumentId, payload.ParentMessageId, payload.Body,
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt);
        var newId = writer.AddChatMessage(
            message, documentId, parentMessageId, context.TenantId, userId, serviceAccountId,
            mentionUserLookup: id => idMap.TryGetValue(id, out var mapped) ? mapped : null);
        await dbContext.SaveChangesAsync(ct);
        return Applied(documentId, newId, new Dictionary<Guid, Guid> { [payload.Id] = newId });
    }

    private async Task<OfflineSyncItemOutcome> AnnotationAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationAnnotationPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        if (!idMap.TryGetValue(payload.DocumentId, out var documentId)
            || !idMap.TryGetValue(payload.DocumentVersionId, out var versionId))
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The annotation references an unmapped document or version.");
        }

        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var annotation = new ArchiveAnnotation(
            payload.Id, payload.DocumentId, payload.DocumentVersionId, payload.PageIndex, payload.Kind,
            payload.PositionX, payload.PositionY, payload.Width, payload.Height, payload.Points,
            payload.Text, payload.Color, payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt);
        var newId = writer.AddAnnotation(annotation, documentId, versionId, context.TenantId, userId, serviceAccountId);
        await dbContext.SaveChangesAsync(ct);
        return Applied(documentId, newId, new Dictionary<Guid, Guid> { [payload.Id] = newId },
            etag: await DocumentEtagAsync(documentId, ct));
    }

    private async Task<OfflineSyncItemOutcome> ReferenceAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationReferencePayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        if (!idMap.TryGetValue(payload.ParentFolderId, out var parentFolderId)
            || !idMap.TryGetValue(payload.TargetDocumentId, out var targetDocumentId))
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The reference references an unmapped folder or target document.");
        }

        var (userId, serviceAccountId) = ResolveCreator(
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, idMap, context.ServiceAccountId);
        var reference = new ArchiveReference(
            payload.Id, payload.ParentFolderId, payload.TargetDocumentId,
            payload.CreatedByUserId, payload.CreatedByServiceAccountId, payload.CreatedAt);
        var newId = writer.AddReference(reference, parentFolderId, targetDocumentId, context.TenantId, userId, serviceAccountId);
        await dbContext.SaveChangesAsync(ct);
        return Applied(targetDocumentId, newId, new Dictionary<Guid, Guid> { [payload.Id] = newId },
            etag: await DocumentEtagAsync(parentFolderId, ct));
    }

    private async Task<OfflineSyncItemOutcome> AclAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationAclPayload>(entry, out var payload, out var refusal))
        {
            return refusal!;
        }

        if (!idMap.TryGetValue(payload.DocumentId, out var documentId))
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The ACL grant references an unmapped document.");
        }

        Guid? userId = payload.UserId is { } u && idMap.TryGetValue(u, out var mappedUser) ? mappedUser : null;
        Guid? groupId = payload.GroupId is { } g && idMap.TryGetValue(g, out var mappedGroup) ? mappedGroup : null;
        Guid? serviceAccountId = payload.ServiceAccountId is { } s && idMap.TryGetValue(s, out var mappedService) ? mappedService : null;
        var acl = new ArchiveAcl(
            payload.DocumentId, payload.UserId, payload.GroupId, payload.ServiceAccountId,
            payload.CanSee, payload.CanReadContent, payload.CanEditContent, payload.CanEditIndexData,
            payload.CanDelete, payload.CanCreateSubItems, payload.CanMove, payload.CanManagePermissions, payload.CanAnnotate);
        await writer.AddAclEntryAsync(documentId, acl, context.TenantId, userId, groupId, serviceAccountId, ct);
        await dbContext.SaveChangesAsync(ct);
        return Applied(documentId, null, new Dictionary<Guid, Guid>(),
            etag: await DocumentEtagAsync(documentId, ct));
    }

    private static (Guid? UserId, Guid? ServiceAccountId) ResolveCreator(
        Guid? sourceUserId, Guid? sourceServiceAccountId, IReadOnlyDictionary<Guid, Guid> idMap, Guid fallbackServiceAccountId)
    {
        if (sourceUserId is { } u && idMap.TryGetValue(u, out var targetUser))
        {
            return (targetUser, null);
        }

        if (sourceServiceAccountId is { } s && idMap.TryGetValue(s, out var targetService))
        {
            return (null, targetService);
        }

        return (null, fallbackServiceAccountId == Guid.Empty ? null : fallbackServiceAccountId);
    }

    private static bool TryPayload<T>(SyncJournalEntry entry, out T payload, out OfflineSyncItemOutcome? refusal)
    {
        try
        {
            payload = SyncJournal.PayloadOf<T>(entry);
            refusal = null;
            return true;
        }
        catch (SyncException exception)
        {
            payload = default!;
            refusal = Refused("MIGRATION_INVALID_ENTRY", exception.Message);
            return false;
        }
    }

    private static OfflineSyncItemOutcome Applied(
        Guid? documentId, Guid? entityId, Dictionary<Guid, Guid> ids,
        string? etag = null, string? fingerprint = null, bool? owned = null)
    {
        var result = new MigrationResultMap(documentId, entityId, ids.Count == 0 ? null : ids, fingerprint, owned);
        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, documentId, entityId, etag,
            ResultJson: MigrationOperations.SerializeResult(result));
    }

    private static OfflineSyncItemOutcome Refused(string code, string detail) =>
        new(OfflineSyncItemOutcomeKind.Refused, ResultCode: code, Detail: detail);

    private async Task<string?> DocumentEtagAsync(Guid documentId, CancellationToken ct) =>
        (await dbContext.Documents.AsNoTracking().Where(d => d.Id == documentId)
            .Select(d => (Guid?)d.ConcurrencyToken).SingleOrDefaultAsync(ct))?.ToString();

    private async Task<string> MaskFingerprintAsync(Guid maskVersionId, CancellationToken ct)
    {
        var version = await dbContext.MaskVersions.AsNoTracking().SingleAsync(v => v.Id == maskVersionId, ct);
        var fields = await dbContext.FieldDefinitions.AsNoTracking().Where(f => f.MaskVersionId == maskVersionId).ToListAsync(ct);
        var defaultLabel = version.DefaultSensitivityLabelId is { } labelId
            ? await dbContext.SensitivityLabelDefinitions.AsNoTracking().Where(l => l.Id == labelId).Select(l => l.Name).SingleOrDefaultAsync(ct)
            : null;
        return OfflineSyncFingerprint.MaskSchema(
            version.Name, version.ReviewSlaDays, version.RetentionYears, defaultLabel,
            fields.Select(f => new MigrationFieldPayload(
                f.Id, f.Name, (int)f.DataType, f.IsRequired, f.IsList, f.FormatPattern, f.MaxTextLength, f.MinValue, f.MaxValue)));
    }
}
