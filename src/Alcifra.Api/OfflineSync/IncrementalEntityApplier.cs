using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Domain.SourceExporters;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Applies the structural deltas of an incremental source-exporter batch (ADR 1242, slice 4): label, user, service
/// account, group and group-membership changes and safe mask schema versions. Every entity must be owned through
/// <see cref="SourceExporterEntityLink"/>; the target entity's current state fingerprint is compared to the base
/// the exporter last synced, so an edit made in Alcifra becomes a conflict instead of a silent overwrite.
/// </summary>
public sealed class IncrementalEntityApplier(
    AlcifraDbContext dbContext,
    RepositoryImportWriter writer,
    SourceExporterScope scope)
{
    public async Task<OfflineSyncItemOutcome> ApplyAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct) =>
        entry.Operation switch
        {
            SyncOperationKind.MigrationLabelUpdate => await LabelUpdateAsync(entry, context, ct),
            SyncOperationKind.MigrationUserUpdate => await UserUpdateAsync(entry, context, ct),
            SyncOperationKind.MigrationServiceAccountUpdate => await ServiceAccountUpdateAsync(entry, context, ct),
            SyncOperationKind.MigrationGroupUpdate => await GroupUpdateAsync(entry, context, ct),
            SyncOperationKind.MigrationGroupMembershipChange => await GroupMembershipChangeAsync(entry, idMap, context, ct),
            SyncOperationKind.MigrationMaskUpdate => await MaskUpdateAsync(entry, context, ct),
            _ => Refused("OFFLINE_SYNC_OPERATION_UNSUPPORTED", $"The operation '{entry.Operation}' is not an incremental entity delta."),
        };

    private async Task<OfflineSyncItemOutcome> LabelUpdateAsync(
        SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationLabelUpdatePayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (await scope.FindOwnedLinkAsync(SourceExporterEntityKind.Label, payload.SourceLabelId, context, ct) is not { } labelId)
        {
            return NotOwned("label");
        }

        var label = await dbContext.SensitivityLabelDefinitions.SingleOrDefaultAsync(l => l.Id == labelId, ct);
        if (label is null)
        {
            return Refused("LABEL_NOT_FOUND", "The source-owned sensitivity label no longer exists.");
        }

        var currentFp = OfflineSyncFingerprint.Label(label.Name, label.Rank, label.Color, label.Watermark, label.RetiredAt is not null);
        var desiredName = payload.Removed ? label.Name : payload.Name;
        var desiredRank = payload.Removed ? label.Rank : payload.Rank;
        var desiredColor = payload.Removed ? label.Color : payload.Color;
        var desiredWatermark = payload.Removed ? label.Watermark : payload.Watermark;
        var desiredRetired = payload.Removed;
        var desiredFp = OfflineSyncFingerprint.Label(desiredName, desiredRank, desiredColor, desiredWatermark, desiredRetired);
        if (string.IsNullOrWhiteSpace(desiredName) || desiredName.Length > 200)
        {
            return Refused("LABEL_NAME_INVALID", "A sensitivity label name must be between 1 and 200 characters.");
        }

        if (CheckBaseAndConflict(entry, "label", labelId, currentFp, desiredFp, null, "label") is { } early)
        {
            return early;
        }

        if (!payload.Removed && await dbContext.SensitivityLabelDefinitions.AnyAsync(
                l => l.Id != label.Id && l.Name == desiredName, ct))
        {
            return Refused("LABEL_NAME_CONFLICT", $"A sensitivity label named '{desiredName}' already exists.");
        }

        label.Name = desiredName;
        label.Rank = desiredRank;
        label.Color = desiredColor;
        label.Watermark = desiredWatermark;
        label.RetiredAt = desiredRetired ? label.RetiredAt ?? DateTimeOffset.UtcNow : null;
        await dbContext.SaveChangesAsync(ct);
        return Applied(labelId, null, new Dictionary<Guid, Guid> { [payload.SourceLabelId] = labelId }, desiredFp);
    }

    private async Task<OfflineSyncItemOutcome> UserUpdateAsync(
        SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationUserUpdatePayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (await scope.FindOwnedLinkAsync(SourceExporterEntityKind.User, payload.SourceUserId, context, ct) is not { } userId)
        {
            return NotOwned("user");
        }

        var user = await dbContext.Users.SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
        {
            return Refused("USER_NOT_FOUND", "The source-owned user no longer exists.");
        }

        var currentFp = OfflineSyncFingerprint.User(user.Email, user.DisplayName, user.IsActive, user.ClearanceRank);
        var desiredActive = payload.IsActive ?? user.IsActive;
        var desiredClearance = payload.ClearanceRank ?? user.ClearanceRank;
        var desiredFp = OfflineSyncFingerprint.User(user.Email, payload.DisplayName, desiredActive, desiredClearance);
        if (string.IsNullOrWhiteSpace(payload.DisplayName) || payload.DisplayName.Length > 200)
        {
            return Refused("USER_DISPLAY_NAME_INVALID", "A user display name must be between 1 and 200 characters.");
        }

        if (CheckBaseAndConflict(entry, "user", userId, currentFp, desiredFp, user.ConcurrencyToken.ToString(), "user") is { } early)
        {
            return early;
        }

        user.DisplayName = payload.DisplayName;
        user.IsActive = desiredActive;
        user.ClearanceRank = desiredClearance;
        await dbContext.SaveChangesAsync(ct);
        return Applied(userId, user.ConcurrencyToken.ToString(), new Dictionary<Guid, Guid> { [payload.SourceUserId] = userId }, desiredFp);
    }

    private async Task<OfflineSyncItemOutcome> ServiceAccountUpdateAsync(
        SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationServiceAccountUpdatePayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (await scope.FindOwnedLinkAsync(SourceExporterEntityKind.ServiceAccount, payload.SourceServiceAccountId, context, ct) is not { } accountId)
        {
            return NotOwned("service account");
        }

        var account = await dbContext.ServiceAccounts.SingleOrDefaultAsync(s => s.Id == accountId, ct);
        if (account is null)
        {
            return Refused("SERVICE_ACCOUNT_NOT_FOUND", "The source-owned service account no longer exists.");
        }

        var currentFp = OfflineSyncFingerprint.ServiceAccount(account.Name, account.IsActive, account.ClearanceRank);
        var desiredActive = payload.IsActive ?? account.IsActive;
        var desiredClearance = payload.ClearanceRank ?? account.ClearanceRank;
        var desiredName = string.IsNullOrWhiteSpace(payload.Name) ? account.Name : payload.Name;
        var desiredFp = OfflineSyncFingerprint.ServiceAccount(desiredName, desiredActive, desiredClearance);
        if (CheckBaseAndConflict(entry, "serviceAccount", accountId, currentFp, desiredFp,
                account.ConcurrencyToken.ToString(), "serviceAccount") is { } early)
        {
            return early;
        }

        if (desiredName != account.Name && await dbContext.ServiceAccounts.AnyAsync(s => s.Id != account.Id && s.Name == desiredName, ct))
        {
            return Refused("SERVICE_ACCOUNT_NAME_CONFLICT", $"A service account named '{desiredName}' already exists.");
        }

        account.Name = desiredName;
        account.IsActive = desiredActive;
        account.ClearanceRank = desiredClearance;
        await dbContext.SaveChangesAsync(ct);
        return Applied(accountId, account.ConcurrencyToken.ToString(),
            new Dictionary<Guid, Guid> { [payload.SourceServiceAccountId] = accountId }, desiredFp);
    }

    private async Task<OfflineSyncItemOutcome> GroupUpdateAsync(
        SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationGroupUpdatePayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (await scope.FindOwnedLinkAsync(SourceExporterEntityKind.Group, payload.SourceGroupId, context, ct) is not { } groupId)
        {
            return NotOwned("group");
        }

        var group = await dbContext.Groups.SingleOrDefaultAsync(g => g.Id == groupId, ct);
        if (group is null)
        {
            return Refused("GROUP_NOT_FOUND", "The source-owned group no longer exists.");
        }

        var currentFp = OfflineSyncFingerprint.Group(group.Name, group.ClearanceRank);
        var desiredName = payload.Removed || string.IsNullOrWhiteSpace(payload.Name) ? group.Name : payload.Name;
        var desiredClearance = payload.Removed ? group.ClearanceRank : payload.ClearanceRank ?? group.ClearanceRank;
        var desiredFp = OfflineSyncFingerprint.Group(desiredName, desiredClearance);
        if (CheckBaseAndConflict(entry, "group", groupId, currentFp, desiredFp,
                group.ConcurrencyToken.ToString(), "group") is { } early)
        {
            return early;
        }

        if (!payload.Removed && desiredName != group.Name && await dbContext.Groups.AnyAsync(
                g => g.Id != group.Id && g.ParentGroupId == null && g.Name == desiredName, ct))
        {
            return Refused("GROUP_NAME_CONFLICT", $"A group named '{desiredName}' already exists.");
        }

        if (payload.Removed)
        {
            var memberships = await dbContext.GroupMemberships.Where(m => m.GroupId == groupId).ToListAsync(ct);
            dbContext.GroupMemberships.RemoveRange(memberships);
        }
        else
        {
            group.Name = desiredName;
            group.ClearanceRank = desiredClearance;
        }

        await dbContext.SaveChangesAsync(ct);
        return Applied(groupId, group.ConcurrencyToken.ToString(),
            new Dictionary<Guid, Guid> { [payload.SourceGroupId] = groupId }, desiredFp);
    }

    private async Task<OfflineSyncItemOutcome> GroupMembershipChangeAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationGroupMembershipChangePayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (Map(payload.GroupId, idMap) is not { } groupId || Map(payload.UserId, idMap) is not { } userId)
        {
            return Refused("MIGRATION_REFERENCE_UNRESOLVED", "The membership change needs a group and a user id.");
        }

        if (await scope.FindOwnedLinkAsync(SourceExporterEntityKind.Group, payload.GroupId, context, ct) is null
            && await scope.FindOwnedLinkAsync(SourceExporterEntityKind.Group, groupId, context, ct) != groupId)
        {
            return NotOwned("group");
        }

        if (!await dbContext.Groups.AnyAsync(g => g.Id == groupId, ct))
        {
            return Refused("GROUP_NOT_FOUND", "The membership's group was not found.");
        }

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, ct))
        {
            return Refused("USER_NOT_FOUND", "The membership's user was not found.");
        }

        var currentPresent = await dbContext.GroupMemberships.AnyAsync(m => m.GroupId == groupId && m.UserId == userId, ct);
        var currentFp = OfflineSyncFingerprint.GroupMembership(currentPresent);
        var desiredFp = OfflineSyncFingerprint.GroupMembership(payload.Present);
        if (entry.Base?.ItemFingerprint is not { Length: > 0 } baseFp)
        {
            return Refused(OfflineSyncItemApplier.BaseStateRequired, "A membership change needs its base fingerprint.");
        }

        if (!string.Equals(currentFp, baseFp, StringComparison.Ordinal))
        {
            if (currentFp == desiredFp)
            {
                return Applied(groupId, null, new Dictionary<Guid, Guid>(), currentFp);
            }

            return Conflict("groupMembership", groupId, currentFp, null, "The group membership changed on the server since the base.");
        }

        if (currentFp != desiredFp)
        {
            if (payload.Present)
            {
                await writer.AddGroupMembershipAsync(groupId, userId, context.TenantId, ct);
            }
            else
            {
                var membership = await dbContext.GroupMemberships.FirstOrDefaultAsync(m => m.GroupId == groupId && m.UserId == userId, ct);
                if (membership is not null)
                {
                    dbContext.GroupMemberships.Remove(membership);
                }
            }

            await dbContext.SaveChangesAsync(ct);
        }

        return Applied(groupId, null, new Dictionary<Guid, Guid>(), desiredFp);
    }

    private async Task<OfflineSyncItemOutcome> MaskUpdateAsync(
        SyncJournalEntry entry, MigrationBatchContext context, CancellationToken ct)
    {
        if (!TryPayload<MigrationMaskUpdatePayload>(entry, out var payload, out var failure))
        {
            return failure!;
        }

        if (await scope.FindOwnedLinkAsync(SourceExporterEntityKind.Mask, payload.SourceMaskId, context, ct) is not { } maskId)
        {
            return NotOwned("mask");
        }

        var versions = await dbContext.MaskVersions.Where(v => v.MaskId == maskId).ToListAsync(ct);
        var current = versions.SingleOrDefault(v => v.IsCurrent);
        if (current is null)
        {
            return Refused("MASK_NOT_FOUND", "The source-owned mask has no current version.");
        }

        var currentFields = await dbContext.FieldDefinitions.Where(f => f.MaskVersionId == current.Id).ToListAsync(ct);
        var currentLabelName = await LabelNameAsync(current.DefaultSensitivityLabelId, ct);
        var currentFp = OfflineSyncFingerprint.MaskSchema(
            current.Name, current.ReviewSlaDays, current.RetentionYears, currentLabelName,
            currentFields.Select(f => new MigrationFieldPayload(
                f.Id, f.Name, (int)f.DataType, f.IsRequired, f.IsList, f.FormatPattern, f.MaxTextLength, f.MinValue, f.MaxValue)));
        var desiredFp = OfflineSyncFingerprint.MaskSchema(
            payload.Name, payload.ReviewSlaDays, payload.RetentionYears, payload.DefaultSensitivityLabel, payload.Fields);
        if (entry.Base?.ItemFingerprint is not { Length: > 0 } baseFp)
        {
            return Refused(OfflineSyncItemApplier.BaseStateRequired, "A mask schema update needs its base fingerprint.");
        }

        if (string.Equals(currentFp, desiredFp, StringComparison.Ordinal))
        {
            return AppliedMask(maskId, current, currentFields, payload, desiredFp);
        }

        if (!string.Equals(currentFp, baseFp, StringComparison.Ordinal))
        {
            return Conflict("mask", maskId, currentFp, null, "The mask schema changed on the server since the base.");
        }

        if (string.IsNullOrWhiteSpace(payload.Name) || payload.Name.Length > 200)
        {
            return Refused("MASK_NAME_INVALID", "A mask name must be between 1 and 200 characters.");
        }

        var currentByName = currentFields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var field in payload.Fields)
        {
            if (currentByName.TryGetValue(field.Name, out var existing)
                && (int)existing.DataType != field.DataType)
            {
                return Refused("MIGRATION_FIELD_TYPE_CHANGED",
                    $"The data type of field '{field.Name}' changed; existing values are not auto-converted.");
            }
        }

        if (payload.Name != current.Name && await dbContext.MaskVersions.AnyAsync(
                v => v.IsCurrent && v.MaskId != maskId && v.Name == payload.Name, ct))
        {
            return Refused("MASK_NAME_CONFLICT", $"A mask named '{payload.Name}' already exists.");
        }

        Guid? defaultLabelId = null;
        if (!string.IsNullOrWhiteSpace(payload.DefaultSensitivityLabel))
        {
            defaultLabelId = await dbContext.SensitivityLabelDefinitions
                .Where(l => l.Name == payload.DefaultSensitivityLabel).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(ct);
            if (defaultLabelId is null)
            {
                return Refused("MIGRATION_LABEL_NOT_FOUND",
                    $"The default sensitivity label '{payload.DefaultSensitivityLabel}' was not found.");
            }
        }

        var maskVersionIds = versions.Select(v => v.Id).ToList();
        var candidateDocs = await dbContext.Documents
            .Where(d => d.OriginTenantId == context.SourceArchiveId && maskVersionIds.Contains(d.MaskVersionId))
            .ToListAsync(ct);
        var oldDefinitionNames = await dbContext.FieldDefinitions
            .Where(f => maskVersionIds.Contains(f.MaskVersionId))
            .ToDictionaryAsync(f => f.Id, f => f.Name, ct);
        List<FieldValue> candidateValues = candidateDocs.Count == 0
            ? []
            : await dbContext.FieldValues.Where(v => candidateDocs.Select(d => d.Id).Contains(v.DocumentId)).ToListAsync(ct);
        var newNames = payload.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var doc in candidateDocs)
        {
            var present = candidateValues.Where(v => v.DocumentId == doc.Id)
                .Select(v => oldDefinitionNames.GetValueOrDefault(v.FieldDefinitionId))
                .Where(n => n is not null)
                .ToHashSet(StringComparer.Ordinal);
            var missing = payload.Fields.FirstOrDefault(f => f.IsRequired && !present.Contains(f.Name));
            if (missing is not null)
            {
                return Refused("MIGRATION_REQUIRED_FIELD_UNFILLED",
                    $"The new required field '{missing.Name}' has no value on an existing document.");
            }
        }

        var newVersion = new MaskVersion
        {
            Id = Guid.NewGuid(),
            TenantId = context.TenantId,
            MaskId = maskId,
            Name = payload.Name,
            ReviewSlaDays = payload.ReviewSlaDays,
            RetentionYears = payload.RetentionYears,
            DefaultSensitivityLabelId = defaultLabelId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        dbContext.MaskVersions.Add(newVersion);

        var newFieldBySourceId = new Dictionary<Guid, Guid>();
        var newFieldByName = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var order = 0;
        foreach (var field in payload.Fields)
        {
            var entity = new FieldDefinition
            {
                Id = Guid.NewGuid(),
                TenantId = context.TenantId,
                MaskVersionId = newVersion.Id,
                Name = field.Name,
                DataType = (FieldDataType)field.DataType,
                IsRequired = field.IsRequired,
                IsList = field.IsList,
                FormatPattern = field.FormatPattern,
                MaxTextLength = field.MaxTextLength,
                MinValue = field.MinValue,
                MaxValue = field.MaxValue,
                SortOrder = order++,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            dbContext.FieldDefinitions.Add(entity);
            newFieldBySourceId[field.FieldDefinitionId] = entity.Id;
            newFieldByName[field.Name] = entity.Id;
        }

        foreach (var doc in candidateDocs)
        {
            foreach (var value in candidateValues.Where(v => v.DocumentId == doc.Id))
            {
                if (oldDefinitionNames.TryGetValue(value.FieldDefinitionId, out var name)
                    && newNames.Contains(name) && newFieldByName.TryGetValue(name, out var newDefId))
                {
                    value.FieldDefinitionId = newDefId;
                }
            }

            doc.MaskVersionId = newVersion.Id;
        }

        await UpsertLinksAsync(context, payload, newVersion.Id, newFieldBySourceId, ct);
        await dbContext.SaveChangesAsync(ct);

        var ids = new Dictionary<Guid, Guid>(newFieldBySourceId)
        {
            [payload.SourceMaskId] = maskId,
            [payload.SourceMaskVersionId] = newVersion.Id,
        };
        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, ServerEntityId: newVersion.Id,
            ResultJson: MigrationOperations.SerializeResult(new MigrationResultMap(null, newVersion.Id, ids, desiredFp, true)));
    }

    private async Task UpsertLinksAsync(
        MigrationBatchContext context, MigrationMaskUpdatePayload payload, Guid newVersionId,
        Dictionary<Guid, Guid> newFieldBySourceId, CancellationToken ct)
    {
        var existingVersion = await dbContext.SourceExporterEntityLinks.FirstOrDefaultAsync(
            l => l.TenantId == context.TenantId && l.SourceExporterId == context.SourceExporterId
                && l.SourceArchiveId == context.SourceArchiveId
                && l.Kind == SourceExporterEntityKind.MaskVersion
                && l.SourceEntityId == payload.SourceMaskVersionId, ct);
        if (existingVersion is not null)
        {
            existingVersion.TargetEntityId = newVersionId;
            existingVersion.ConcurrencyToken = Guid.NewGuid();
        }
        else
        {
            dbContext.SourceExporterEntityLinks.Add(NewLink(context, SourceExporterEntityKind.MaskVersion, payload.SourceMaskVersionId, newVersionId));
        }

        foreach (var (sourceFieldId, targetFieldId) in newFieldBySourceId)
        {
            var existing = await dbContext.SourceExporterEntityLinks.FirstOrDefaultAsync(
                l => l.TenantId == context.TenantId && l.SourceExporterId == context.SourceExporterId
                    && l.SourceArchiveId == context.SourceArchiveId
                    && l.Kind == SourceExporterEntityKind.FieldDefinition
                    && l.SourceEntityId == sourceFieldId, ct);
            if (existing is not null)
            {
                existing.TargetEntityId = targetFieldId;
                existing.ConcurrencyToken = Guid.NewGuid();
            }
            else
            {
                dbContext.SourceExporterEntityLinks.Add(NewLink(context, SourceExporterEntityKind.FieldDefinition, sourceFieldId, targetFieldId));
            }
        }
    }

    private static SourceExporterEntityLink NewLink(
        MigrationBatchContext context, SourceExporterEntityKind kind, Guid sourceId, Guid targetId) => new()
        {
            Id = Guid.NewGuid(),
            TenantId = context.TenantId,
            SourceExporterId = context.SourceExporterId,
            SourceArchiveId = context.SourceArchiveId,
            Kind = kind,
            SourceEntityId = sourceId,
            TargetEntityId = targetId,
            CreatedAt = DateTimeOffset.UtcNow,
            ConcurrencyToken = Guid.NewGuid(),
        };

    private async Task<string?> LabelNameAsync(Guid? labelId, CancellationToken ct) =>
        labelId is { } id
            ? await dbContext.SensitivityLabelDefinitions.Where(l => l.Id == id).Select(l => l.Name).SingleOrDefaultAsync(ct)
            : null;

    private static OfflineSyncItemOutcome AppliedMask(
        Guid maskId, MaskVersion current, List<FieldDefinition> currentFields, MigrationMaskUpdatePayload payload, string fp)
    {
        var fieldsByName = currentFields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var ids = new Dictionary<Guid, Guid>
        {
            [payload.SourceMaskId] = maskId,
            [payload.SourceMaskVersionId] = current.Id,
        };
        foreach (var field in payload.Fields)
        {
            if (fieldsByName.TryGetValue(field.Name, out var existing))
            {
                ids[field.FieldDefinitionId] = existing.Id;
            }
        }

        return new OfflineSyncItemOutcome(
            OfflineSyncItemOutcomeKind.Applied, ServerEntityId: current.Id,
            ResultJson: MigrationOperations.SerializeResult(new MigrationResultMap(null, current.Id, ids, fp, true)));
    }

    private static OfflineSyncItemOutcome? CheckBaseAndConflict(
        SyncJournalEntry entry, string conflictKind, Guid entityId, string currentFp, string desiredFp,
        string? etag, string refusalEntityName)
    {
        if (entry.Base?.ItemFingerprint is not { Length: > 0 } baseFp)
        {
            return Refused(OfflineSyncItemApplier.BaseStateRequired, $"A {refusalEntityName} update needs its base fingerprint.");
        }

        if (string.Equals(currentFp, desiredFp, StringComparison.Ordinal))
        {
            return Applied(entityId, etag, new Dictionary<Guid, Guid>(), desiredFp);
        }

        if (!string.Equals(currentFp, baseFp, StringComparison.Ordinal))
        {
            return Conflict(conflictKind, entityId, currentFp, etag,
                $"The {refusalEntityName} changed on the server since the base.");
        }

        return null;
    }

    private static OfflineSyncItemOutcome NotOwned(string kind) =>
        Refused(SourceExporterScope.NotOwned, $"This {kind} was not created by the source exporter and cannot be changed by incremental sync.");

    private static OfflineSyncItemOutcome Applied(
        Guid entityId, string? etag, Dictionary<Guid, Guid> ids, string fingerprint) =>
        new(OfflineSyncItemOutcomeKind.Applied, ServerEntityId: entityId, Etag: etag,
            ResultJson: MigrationOperations.SerializeResult(new MigrationResultMap(null, entityId, ids.Count == 0 ? null : ids, fingerprint, true)));

    private static OfflineSyncItemOutcome Conflict(
        string kind, Guid entityId, string currentFp, string? etag, string detail) =>
        new(OfflineSyncItemOutcomeKind.Conflicted, ServerEntityId: entityId, Etag: etag,
            ResultCode: OfflineSyncItemApplier.ConflictCode, Detail: detail,
            Conflict: new OfflineSyncConflict
            {
                Kind = kind,
                EntityId = entityId,
                Etag = etag,
                CurrentFingerprint = currentFp,
                Present = true,
            });

    private static OfflineSyncItemOutcome Refused(string code, string detail) =>
        new(OfflineSyncItemOutcomeKind.Refused, ResultCode: code, Detail: detail);

    private static Guid? Map(Guid? id, IReadOnlyDictionary<Guid, Guid> idMap) =>
        id is { } value && idMap.TryGetValue(value, out var mapped) ? mapped : id;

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
