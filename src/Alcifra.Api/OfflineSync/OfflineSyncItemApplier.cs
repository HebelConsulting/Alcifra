using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Documents;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.OfflineSync;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

public enum OfflineSyncItemOutcomeKind
{
    Applied,
    Conflicted,
    Refused,
}

/// <summary>What one sync entry produced: applied (with mapping), conflicted (with server state) or refused.</summary>
public sealed record OfflineSyncItemOutcome(
    OfflineSyncItemOutcomeKind Kind,
    Guid? DocumentId = null,
    Guid? ServerEntityId = null,
    string? Etag = null,
    string? ResultCode = null,
    string? Detail = null,
    OfflineSyncConflict? Conflict = null,
    string? ResultJson = null);

/// <summary>The staged blobs a batch declared, and where their objects live until filed (ADR 1230 slice 4; source-exporter migration batches stage under the exporter's prefix, ADR 1231 slice 3).</summary>
public sealed record OfflineSyncBlobContext(
    Guid TenantId, Guid UserId, Guid ClientBatchId, IReadOnlySet<string> DeclaredSha256,
    OfflineSyncSignerKind SignerKind = OfflineSyncSignerKind.User, Guid? SourceExporterId = null)
{
    public bool Declares(string sha256) => DeclaredSha256.Contains(sha256);

    public string StagingKey(string sha256) => SignerKind == OfflineSyncSignerKind.SourceExporter
        ? ObjectKeyPrefixes.SourceExporterSyncUploads(TenantId, SourceExporterId!.Value) + $"{ClientBatchId:N}/{sha256}"
        : ObjectKeyPrefixes.OfflineSyncUploads(TenantId, UserId) + $"{ClientBatchId:N}/{sha256}";
}

/// <summary>
/// Classifies and applies one existing-document journal entry (ADR 1230 slice 3) against the current server state:
/// unchanged base -> apply through the shared operation; current equals desired -> already applied; otherwise a
/// conflict carrying the current server item. The batch service owns persistence of the result and idempotency
/// ledger; this class owns the item rules and calls the shared operation classes.
/// </summary>
public sealed class OfflineSyncItemApplier(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IndexDataOperation indexData,
    DocumentTagsOperation tags,
    DocumentDeleteOperation deletes,
    AnnotationOperation annotations,
    ChatMessageOperation chat,
    DocumentReferenceOperation references,
    DocumentChildCreationOperation childCreation,
    DocumentVersionFilingOperation versions,
    DocumentRenameOperation renames,
    DocumentMoveOperation moves)
{
    public const string BaseStateRequired = "OFFLINE_SYNC_BASE_STATE_REQUIRED";
    public const string InvalidEntry = "OFFLINE_SYNC_INVALID_ENTRY";
    public const string Unsupported = "OFFLINE_SYNC_OPERATION_UNSUPPORTED";
    public const string ConflictCode = "OFFLINE_SYNC_CONFLICT";
    public const string DependencyWaiting = "OFFLINE_SYNC_DEPENDENCY_WAITING";
    public const string BlobNotDeclared = "OFFLINE_SYNC_BLOB_NOT_DECLARED";

    public async Task<OfflineSyncItemOutcome> ApplyAsync(
        SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap, AuditOfflineOrigin origin,
        OfflineSyncBlobContext blobs, CancellationToken cancellationToken,
        OfflineSyncEtagContext? etags = null)
    {
        etags ??= OfflineSyncEtagContext.For(new Dictionary<Guid, Guid>());
        var target = MapTarget(entry.Target, idMap);
        return entry.Operation switch
        {
            SyncOperationKind.NewFolder => await NewFolderAsync(entry, target, origin, cancellationToken),
            SyncOperationKind.NewDocument => await NewDocumentAsync(entry, target, origin, blobs, cancellationToken),
            SyncOperationKind.NewVersion => await NewVersionAsync(entry, target, origin, idMap, blobs, cancellationToken),
            SyncOperationKind.Rename => await RenameAsync(entry, target, origin, cancellationToken, etags),
            SyncOperationKind.Move => await MoveAsync(entry, target, origin, idMap, cancellationToken, etags),
            SyncOperationKind.IndexFieldSet => await IndexFieldAsync(entry, target, origin, cancellationToken),
            SyncOperationKind.AnnotationAdded => await AnnotationAddedAsync(entry, target, origin, cancellationToken),
            SyncOperationKind.AnnotationUpdated => await AnnotationUpdatedAsync(entry, target, origin, cancellationToken),
            SyncOperationKind.AnnotationDeleted => await AnnotationDeletedAsync(entry, target, origin, cancellationToken),
            SyncOperationKind.ChatMessageAdded => await ChatAddedAsync(entry, target, origin, idMap, cancellationToken),
            SyncOperationKind.ChatMessageEdited => await ChatEditedAsync(entry, target, origin, cancellationToken),
            SyncOperationKind.TagAdded => await TagAsync(entry, target, add: true, origin, cancellationToken),
            SyncOperationKind.TagRemoved => await TagAsync(entry, target, add: false, origin, cancellationToken),
            SyncOperationKind.ReferenceAdded => await ReferenceAddedAsync(entry, target, origin, idMap, cancellationToken),
            SyncOperationKind.ReferenceRemoved => await ReferenceRemovedAsync(entry, target, origin, cancellationToken),
            SyncOperationKind.Delete => await DeleteAsync(entry, target, origin, cancellationToken, etags),
            _ => Refused(Unsupported, $"The operation '{entry.Operation}' is not supported by write-back yet."),
        };
    }

    private async Task<OfflineSyncItemOutcome> IndexFieldAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId || target.FieldDefinitionId is not { } fieldDefinitionId)
        {
            return Refused(InvalidEntry, "An index-field entry needs a document id and a field definition id.");
        }

        if (!TryPayload<IndexFieldPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "An index-field entry needs its base item fingerprint.");
        }

        var document = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"]).AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.ParentId, d.DeletedAt, d.ConcurrencyToken })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        if (document.DeletedAt is not null)
        {
            return Conflict(documentId, null, new OfflineSyncConflict
            {
                Kind = "document",
                EntityId = documentId,
                Name = document.Name,
                ParentId = document.ParentId,
                DocumentEtag = Quote(document.ConcurrencyToken),
                Present = false,
            });
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanEditIndexData)
        {
            return Refused(new DocumentAccessDeniedException("edit index data on"));
        }

        var current = await dbContext.FieldValues.AsNoTracking()
            .Where(v => v.DocumentId == documentId && v.FieldDefinitionId == fieldDefinitionId)
            .OrderBy(v => v.Ordinal).ThenBy(v => v.Id).Select(v => v.Value).ToListAsync(cancellationToken);
        var currentFp = OfflineSyncFingerprint.IndexField(current);
        var desiredFp = OfflineSyncFingerprint.IndexField(payload.Values);
        if (currentFp == baseFingerprint)
        {
            var result = await indexData.SetFieldAsync(documentId, fieldDefinitionId, payload.Values, document.ConcurrencyToken, origin, cancellationToken);
            return Applied(documentId, null, result.Etag.ToString());
        }

        if (currentFp == desiredFp)
        {
            return Applied(documentId, null, document.ConcurrencyToken.ToString());
        }

        return Conflict(documentId, document.ConcurrencyToken.ToString(), new OfflineSyncConflict
        {
            Kind = "indexField",
            EntityId = documentId,
            FieldDefinitionId = fieldDefinitionId,
            Values = current,
            DocumentEtag = Quote(document.ConcurrencyToken),
        });
    }

    private async Task<OfflineSyncItemOutcome> AnnotationAddedAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId || target.VersionId is not { } versionId || target.AnnotationId is not { } proposedId)
        {
            return Refused(InvalidEntry, "An annotation-added entry needs a document, version and annotation id.");
        }

        if (!TryPayload<AnnotationPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanAnnotate)
        {
            return Refused(new DocumentAccessDeniedException("annotate"));
        }

        var desiredFp = OfflineSyncFingerprint.Annotation(payload);
        var existing = await dbContext.DocumentAnnotations.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == proposedId, cancellationToken);
        if (existing is not null)
        {
            if (existing.DocumentId == documentId && existing.DocumentVersionId == versionId
                && OfflineSyncConflictState.AnnotationFingerprint(existing) == desiredFp)
            {
                return Applied(documentId, existing.Id, existing.ConcurrencyToken.ToString());
            }

            // Occupied by a different object: the operation allocates a fresh server id and returns the mapping.
            var fresh = await annotations.CreateAsync(documentId, versionId, ToCreateInput(payload), proposedId: proposedId, origin, cancellationToken);
            return Applied(documentId, fresh.Annotation.Id, fresh.Annotation.ConcurrencyToken.ToString());
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "An annotation-added entry needs its base item fingerprint.");
        }

        if (baseFingerprint != OfflineSyncFingerprint.Absent)
        {
            return Conflict(documentId, null, new OfflineSyncConflict
            {
                Kind = "annotation",
                EntityId = proposedId,
                AnnotationId = proposedId,
                Present = false,
            });
        }

        var result = await annotations.CreateAsync(documentId, versionId, ToCreateInput(payload), proposedId: proposedId, origin, cancellationToken);
        return Applied(documentId, result.Annotation.Id, result.Annotation.ConcurrencyToken.ToString());
    }

    private async Task<OfflineSyncItemOutcome> AnnotationUpdatedAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId || target.VersionId is not { } versionId || target.AnnotationId is not { } annotationId)
        {
            return Refused(InvalidEntry, "An annotation-updated entry needs a document, version and annotation id.");
        }

        if (!TryPayload<AnnotationPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "An annotation-updated entry needs its base item fingerprint.");
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanAnnotate)
        {
            return Refused(new DocumentAccessDeniedException("edit annotations on"));
        }

        var annotation = await dbContext.DocumentAnnotations.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == annotationId && a.DocumentVersionId == versionId && a.DocumentId == documentId, cancellationToken);
        if (annotation is null)
        {
            return baseFingerprint == OfflineSyncFingerprint.Absent
                ? Refused("ANNOTATION_NOT_FOUND", "The annotation was not found.")
                : Conflict(documentId, null, new OfflineSyncConflict
                {
                    Kind = "annotation",
                    EntityId = annotationId,
                    AnnotationId = annotationId,
                    Present = false,
                });
        }

        var currentFp = OfflineSyncConflictState.AnnotationFingerprint(annotation);
        var desiredFp = OfflineSyncFingerprint.Annotation(payload);
        if (currentFp == baseFingerprint)
        {
            var result = await annotations.UpdateAsync(documentId, versionId, annotationId, ToUpdateInput(payload),
                annotation.ConcurrencyToken, origin, cancellationToken);
            return Applied(documentId, annotationId, result.Annotation.ConcurrencyToken.ToString());
        }

        if (currentFp == desiredFp)
        {
            return Applied(documentId, annotationId, annotation.ConcurrencyToken.ToString());
        }

        return Conflict(documentId, annotation.ConcurrencyToken.ToString(), OfflineSyncConflictState.Annotation(annotation));
    }

    private async Task<OfflineSyncItemOutcome> AnnotationDeletedAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId || target.VersionId is not { } versionId || target.AnnotationId is not { } annotationId)
        {
            return Refused(InvalidEntry, "An annotation-deleted entry needs a document, version and annotation id.");
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "An annotation-deleted entry needs its base item fingerprint.");
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanReadContent)
        {
            return Refused(new DocumentAccessDeniedException("delete annotations on"));
        }

        var annotation = await dbContext.DocumentAnnotations.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == annotationId && a.DocumentVersionId == versionId && a.DocumentId == documentId, cancellationToken);
        if (annotation is null)
        {
            return Applied(documentId, null, null);
        }

        var currentFp = OfflineSyncConflictState.AnnotationFingerprint(annotation);
        if (currentFp != baseFingerprint)
        {
            return Conflict(documentId, annotation.ConcurrencyToken.ToString(), OfflineSyncConflictState.Annotation(annotation));
        }

        await annotations.DeleteAsync(documentId, versionId, annotationId, annotation.ConcurrencyToken, origin, cancellationToken);
        return Applied(documentId, null, null);
    }

    private async Task<OfflineSyncItemOutcome> ChatAddedAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin,
        IReadOnlyDictionary<Guid, Guid> idMap, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId)
        {
            return Refused(InvalidEntry, "A chat-message entry needs a document id.");
        }

        if (!TryPayload<ChatMessagePayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanSee)
        {
            return Refused(new DocumentAccessDeniedException("comment on"));
        }

        var parentMessageId = Map(payload.ParentMessageId, idMap) ?? payload.ParentMessageId;
        if (target.ChatMessageId is { } proposedId)
        {
            var existing = await dbContext.ChatMessages.AsNoTracking().SingleOrDefaultAsync(c => c.Id == proposedId, cancellationToken);
            if (existing is not null)
            {
                if (existing.DocumentId == documentId && existing.Body == payload.Body && existing.ParentMessageId == parentMessageId)
                {
                    return Applied(documentId, existing.Id, null);
                }

                var fresh = await chat.AddAsync(documentId, payload.Body, parentMessageId, proposedId, origin, cancellationToken);
                return Applied(documentId, fresh.Message.Id, null);
            }
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "A chat-message entry needs its base item fingerprint.");
        }

        if (baseFingerprint != OfflineSyncFingerprint.Absent)
        {
            return Conflict(documentId, null, new OfflineSyncConflict
            {
                Kind = "chat",
                EntityId = target.ChatMessageId,
                Present = false,
            });
        }

        var result = await chat.AddAsync(documentId, payload.Body, parentMessageId, target.ChatMessageId, origin, cancellationToken);
        return Applied(documentId, result.Message.Id, null);
    }

    private async Task<OfflineSyncItemOutcome> ChatEditedAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId || target.ChatMessageId is not { } messageId)
        {
            return Refused(InvalidEntry, "A chat-message edit needs a document id and a message id.");
        }

        if (!TryPayload<ChatMessagePayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "A chat-message edit needs its base item fingerprint.");
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanSee)
        {
            return Refused(new DocumentAccessDeniedException("edit"));
        }

        var message = await dbContext.ChatMessages.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == messageId && c.DocumentId == documentId, cancellationToken);
        if (message is null)
        {
            return Conflict(documentId, null, new OfflineSyncConflict
            {
                Kind = "chat",
                EntityId = messageId,
                Present = false,
            });
        }

        var currentFp = OfflineSyncFingerprint.ChatMessage(message.Body, message.ParentMessageId);
        var desiredFp = OfflineSyncFingerprint.ChatMessage(payload.Body, message.ParentMessageId);
        if (currentFp == baseFingerprint)
        {
            var result = await chat.EditAsync(documentId, messageId, payload.Body, message.ConcurrencyToken, origin,
                cancellationToken);
            return Applied(documentId, messageId, result.Message.ConcurrencyToken.ToString());
        }

        if (currentFp == desiredFp)
        {
            return Applied(documentId, messageId, message.ConcurrencyToken.ToString());
        }

        return Conflict(documentId, message.ConcurrencyToken.ToString(), new OfflineSyncConflict
        {
            Kind = "chat",
            EntityId = messageId,
            Body = message.Body,
            ParentMessageId = message.ParentMessageId,
            Etag = message.ConcurrencyToken.ToString(),
            UpdatedAt = message.EditedAt ?? message.CreatedAt,
            Present = true,
        });
    }

    private async Task<OfflineSyncItemOutcome> TagAsync(
        SyncJournalEntry entry, SyncJournalTarget target, bool add, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId)
        {
            return Refused(InvalidEntry, "A tag entry needs a document id.");
        }

        if (!TryPayload<TagPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        var tag = TagSetWriter.Normalize(payload.Tag);
        if (tag.Length == 0)
        {
            return Refused("INVALID_TAG", "A tag must be between 1 and 100 characters.");
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "A tag entry needs its base item fingerprint.");
        }

        var document = await dbContext.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.DeletedAt, d.ConcurrencyToken })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanEditIndexData)
        {
            return Refused(new DocumentAccessDeniedException("edit tags on"));
        }

        var present = await dbContext.DocumentTags.AsNoTracking().AnyAsync(t => t.DocumentId == documentId && t.Tag == tag, cancellationToken);
        var currentFp = OfflineSyncFingerprint.Tag(present, tag);
        var desiredFp = OfflineSyncFingerprint.Tag(add, tag);
        if (currentFp == baseFingerprint)
        {
            var result = add
                ? await tags.AddAsync(documentId, tag, origin, cancellationToken, document.ConcurrencyToken)
                : await tags.RemoveAsync(documentId, tag, origin, cancellationToken, document.ConcurrencyToken);
            return Applied(documentId, null, result.Etag.ToString());
        }

        if (currentFp == desiredFp)
        {
            return Applied(documentId, null, document.ConcurrencyToken.ToString());
        }

        return Conflict(documentId, document.ConcurrencyToken.ToString(), new OfflineSyncConflict
        {
            Kind = "tag",
            EntityId = documentId,
            Tag = tag,
            Present = present,
        });
    }

    private async Task<OfflineSyncItemOutcome> ReferenceAddedAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin,
        IReadOnlyDictionary<Guid, Guid> idMap, CancellationToken cancellationToken)
    {
        if ((target.ParentId ?? target.DocumentId) is not { } folderId)
        {
            return Refused(InvalidEntry, "A reference-added entry needs a folder id.");
        }

        if (!TryPayload<ReferencePayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "A reference-added entry needs its base item fingerprint.");
        }

        var rights = await access.GetCallerRightsAsync(folderId, cancellationToken);
        if (!rights.CanCreateSubItems)
        {
            return Refused(new DocumentAccessDeniedException("place references in"));
        }

        var targetDocumentId = Map(payload.TargetDocumentId, idMap) ?? payload.TargetDocumentId;
        var proposedId = target.ReferenceId;
        if (proposedId is { } given)
        {
            var byId = await dbContext.DocumentReferences.AsNoTracking()
                .Where(r => r.Id == given)
                .Select(r => new { r.Id, r.ParentFolderId, r.TargetDocumentId })
                .SingleOrDefaultAsync(cancellationToken);
            if (byId is not null)
            {
                if (byId.ParentFolderId == folderId && byId.TargetDocumentId == targetDocumentId)
                {
                    return Applied(targetDocumentId, byId.Id, null);
                }

                // Occupied by a different reference: the operation allocates a fresh id and returns the mapping.
                var fresh = await references.CreateAsync(folderId, targetDocumentId, given, origin, cancellationToken);
                return Applied(targetDocumentId, fresh.Reference.Id, null);
            }
        }

        var existing = await dbContext.DocumentReferences.AsNoTracking()
            .Where(r => r.ParentFolderId == folderId && r.TargetDocumentId == targetDocumentId)
            .Select(r => (Guid?)r.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return Applied(targetDocumentId, existing, null);
        }

        if (baseFingerprint != OfflineSyncFingerprint.Absent)
        {
            return Conflict(targetDocumentId, null, new OfflineSyncConflict
            {
                Kind = "reference",
                EntityId = proposedId,
                ReferenceId = proposedId,
                TargetDocumentId = targetDocumentId,
                Present = false,
            });
        }

        var result = await references.CreateAsync(folderId, targetDocumentId, proposedId, origin, cancellationToken);
        return Applied(targetDocumentId, result.Reference.Id, null);
    }

    private async Task<OfflineSyncItemOutcome> ReferenceRemovedAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if ((target.ParentId ?? target.DocumentId) is not { } folderId || target.ReferenceId is not { } referenceId)
        {
            return Refused(InvalidEntry, "A reference-removed entry needs a folder and reference id.");
        }

        if (BaseFingerprint(entry) is not { } baseFingerprint)
        {
            return Refused(BaseStateRequired, "A reference-removed entry needs its base item fingerprint.");
        }

        var rights = await access.GetCallerRightsAsync(folderId, cancellationToken);
        if (!rights.CanCreateSubItems)
        {
            return Refused(new DocumentAccessDeniedException("remove references from"));
        }

        var reference = await dbContext.DocumentReferences.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == referenceId && r.ParentFolderId == folderId, cancellationToken);
        if (reference is null)
        {
            return Applied(folderId, null, null);
        }

        var currentFp = OfflineSyncFingerprint.Reference(true, reference.TargetDocumentId);
        if (currentFp != baseFingerprint)
        {
            return Conflict(folderId, null, new OfflineSyncConflict
            {
                Kind = "reference",
                EntityId = referenceId,
                ReferenceId = referenceId,
                TargetDocumentId = reference.TargetDocumentId,
                Present = true,
            });
        }

        await references.DeleteAsync(folderId, referenceId, origin, cancellationToken);
        return Applied(reference.TargetDocumentId, null, null);
    }

    private async Task<OfflineSyncItemOutcome> DeleteAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken,
        OfflineSyncEtagContext etags)
    {
        if (target.DocumentId is not { } documentId)
        {
            return Refused(InvalidEntry, "A delete entry needs a document id.");
        }

        if (entry.Base?.DocumentEtag is not { Length: > 0 } baseEtag)
        {
            return Refused(BaseStateRequired, "A delete entry needs the base document ETag.");
        }

        var document = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"]).AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.ParentId, d.DeletedAt, d.ConcurrencyToken })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanDelete)
        {
            return Refused(new DocumentAccessDeniedException("delete"));
        }

        if (document.DeletedAt is not null)
        {
            return Applied(documentId, null, null);
        }

        var currentEtag = Quote(document.ConcurrencyToken);
        if (etags.BaseStillValid(documentId, baseEtag, currentEtag))
        {
            await deletes.DeleteAsync(documentId, document.ConcurrencyToken, origin, cancellationToken);
            return Applied(documentId, null, null);
        }

        return Conflict(documentId, null, new OfflineSyncConflict
        {
            Kind = "document",
            EntityId = documentId,
            Name = document.Name,
            ParentId = document.ParentId,
            DocumentEtag = currentEtag,
            Present = true,
        });
    }

    private async Task<OfflineSyncItemOutcome> NewFolderAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } proposedDocument || proposedDocument == Guid.Empty
            || target.ParentId is not { } parentId)
        {
            return Refused(InvalidEntry, "A new-folder entry needs a proposed folder id and a parent folder id.");
        }

        if (!TryPayload<NewFolderPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        var created = await childCreation.CreateAsync(new DocumentChildCreateInput(
            parentId, payload.Name, MaskVersionId: payload.MaskVersionId, ProposedId: proposedDocument), origin, cancellationToken);
        return Applied(created.DocumentId, null, created.ConcurrencyToken.ToString());
    }

    private async Task<OfflineSyncItemOutcome> NewDocumentAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin,
        OfflineSyncBlobContext blobs, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } proposedDocument || proposedDocument == Guid.Empty
            || target.ParentId is not { } parentId)
        {
            return Refused(InvalidEntry, "A new-document entry needs a proposed document id and a parent folder id.");
        }

        if (!TryPayload<NewDocumentPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (!(await access.GetCallerRightsAsync(parentId, cancellationToken)).CanCreateSubItems)
        {
            return Refused(new DocumentAccessDeniedException("create children in"));
        }

        string? sha = null;
        if (!string.IsNullOrWhiteSpace(payload.Sha256))
        {
            sha = NormalizeSha(payload.Sha256);
            if (!blobs.Declares(sha))
            {
                return Refused(BlobNotDeclared, $"The batch declares no blob with SHA-256 '{sha}'.");
            }

            if (!payload.AllowDuplicate && await versions.FindDuplicatesAsync(Guid.Empty, sha, cancellationToken) is { Count: > 0 } candidates)
            {
                return Conflict(proposedDocument, null, OfflineSyncConflictState.Duplicate(proposedDocument, candidates));
            }
        }

        var fileExtension = string.IsNullOrWhiteSpace(payload.FileExtension)
            ? Path.GetExtension(payload.Name)
            : payload.FileExtension.Trim();
        var created = await childCreation.CreateAsync(new DocumentChildCreateInput(
            parentId, payload.Name, MaskVersionId: payload.MaskVersionId, ProposedId: proposedDocument,
            EnqueueIndex: sha is null), origin, cancellationToken);
        if (sha is null)
        {
            return Applied(created.DocumentId, null, created.ConcurrencyToken.ToString());
        }

        var filed = await versions.FileStagedAsync(new DocumentVersionFileInput(
            created.DocumentId, sha, fileExtension, payload.DocumentDate, payload.DocumentTime, payload.Comment,
            target.VersionId, blobs.StagingKey(sha), payload.AllowDuplicate), origin, cancellationToken);
        return Applied(created.DocumentId, filed.VersionId, filed.DocumentEtag.ToString());
    }

    private async Task<OfflineSyncItemOutcome> NewVersionAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin,
        IReadOnlyDictionary<Guid, Guid> idMap, OfflineSyncBlobContext blobs, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } documentId)
        {
            return Refused(InvalidEntry, "A new-version entry needs a document id.");
        }

        if (!TryPayload<NewVersionPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        var sha = NormalizeSha(payload.Sha256);
        if (sha.Length == 0)
        {
            return Refused(InvalidEntry, "A new-version entry needs its content SHA-256.");
        }

        if (!blobs.Declares(sha))
        {
            return Refused(BlobNotDeclared, $"The batch declares no blob with SHA-256 '{sha}'.");
        }

        var document = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"]).AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.DeletedAt, d.ConcurrencyToken, d.CurrentVersionId })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        if (document.DeletedAt is not null)
        {
            return Conflict(documentId, null, new OfflineSyncConflict
            {
                Kind = "document",
                EntityId = documentId,
                Name = document.Name,
                DocumentEtag = Quote(document.ConcurrencyToken),
                Present = false,
            });
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanEditContent)
        {
            return Refused(new DocumentAccessDeniedException("add a version to"));
        }

        if (entry.Base is null)
        {
            return Refused(BaseStateRequired, "A new-version entry needs its base version state.");
        }

        var baseVersionId = Map(entry.Base.VersionId, idMap);
        var baseSha = entry.Base.Sha256;
        var current = await CurrentVersion.ResolveAsync(
            dbContext.DocumentVersions.AsNoTracking(), documentId, document.CurrentVersionId, cancellationToken);
        if (current is null)
        {
            if (baseVersionId is not null || !string.IsNullOrEmpty(baseSha))
            {
                return Conflict(documentId, Quote(document.ConcurrencyToken),
                    OfflineSyncConflictState.Version(documentId, document.Name, null));
            }
        }
        else
        {
            if (baseVersionId is null || string.IsNullOrEmpty(baseSha))
            {
                return Refused(BaseStateRequired, "A new-version entry needs its base version id and hash.");
            }

            if (current.Id != baseVersionId
                || !string.Equals(current.Sha256Hash, baseSha, StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(documentId, Quote(document.ConcurrencyToken),
                    OfflineSyncConflictState.Version(documentId, document.Name, current));
            }
        }

        if (!payload.AllowDuplicate && await versions.FindDuplicatesAsync(documentId, sha, cancellationToken) is { Count: > 0 } candidates)
        {
            return Conflict(documentId, null, OfflineSyncConflictState.Duplicate(documentId, candidates));
        }

        var fileExtension = string.IsNullOrWhiteSpace(payload.FileExtension)
            ? Path.GetExtension(document.Name)
            : payload.FileExtension.Trim();
        var filed = await versions.FileStagedAsync(new DocumentVersionFileInput(
            documentId, sha, fileExtension, payload.DocumentDate, payload.DocumentTime, payload.Comment,
            target.VersionId, blobs.StagingKey(sha), payload.AllowDuplicate), origin, cancellationToken);
        return Applied(documentId, filed.VersionId, filed.DocumentEtag.ToString());
    }

    private async Task<OfflineSyncItemOutcome> RenameAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin, CancellationToken cancellationToken,
        OfflineSyncEtagContext etags)
    {
        if (target.DocumentId is not { } documentId)
        {
            return Refused(InvalidEntry, "A rename entry needs a document id.");
        }

        if (!TryPayload<RenamePayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (entry.Base?.DocumentEtag is not { Length: > 0 } baseEtag)
        {
            return Refused(BaseStateRequired, "A rename entry needs the base document ETag.");
        }

        var document = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"]).AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.ParentId, d.DeletedAt, d.ConcurrencyToken })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        if (document.DeletedAt is not null)
        {
            return Conflict(documentId, null, OfflineSyncConflictState.Document(documentId, document.Name, document.ParentId, document.ConcurrencyToken, present: false));
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanEditIndexData)
        {
            return Refused(new DocumentAccessDeniedException("rename"));
        }

        if (!etags.BaseStillValid(documentId, baseEtag, Quote(document.ConcurrencyToken)))
        {
            return Conflict(documentId, Quote(document.ConcurrencyToken), OfflineSyncConflictState.Document(documentId, document.Name, document.ParentId, document.ConcurrencyToken, present: true));
        }

        var result = await renames.RenameAsync(documentId, payload.Name, document.ConcurrencyToken, origin, cancellationToken);
        return Applied(documentId, null, result.Etag.ToString());
    }

    private async Task<OfflineSyncItemOutcome> MoveAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin,
        IReadOnlyDictionary<Guid, Guid> idMap, CancellationToken cancellationToken, OfflineSyncEtagContext etags)
    {
        if (target.DocumentId is not { } documentId)
        {
            return Refused(InvalidEntry, "A move entry needs a document id.");
        }

        if (!TryPayload<MovePayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (entry.Base?.DocumentEtag is not { Length: > 0 } baseEtag)
        {
            return Refused(BaseStateRequired, "A move entry needs the base document ETag.");
        }

        var document = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"]).AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.ParentId, d.DeletedAt, d.ConcurrencyToken })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            return Refused("DOCUMENT_NOT_FOUND", "The document was not found.");
        }

        if (document.DeletedAt is not null)
        {
            return Conflict(documentId, null, OfflineSyncConflictState.Document(documentId, document.Name, document.ParentId, document.ConcurrencyToken, present: false));
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanMove)
        {
            return Refused(new DocumentAccessDeniedException("move"));
        }

        if (!etags.BaseStillValid(documentId, baseEtag, Quote(document.ConcurrencyToken)))
        {
            return Conflict(documentId, Quote(document.ConcurrencyToken), OfflineSyncConflictState.Document(documentId, document.Name, document.ParentId, document.ConcurrencyToken, present: true));
        }

        var parentId = Map(payload.ParentId, idMap) ?? payload.ParentId;
        var result = await moves.MoveAsync(documentId, parentId, document.ConcurrencyToken, origin, cancellationToken);
        return Applied(documentId, null, result.Etag.ToString());
    }

    private static AnnotationCreateInput ToCreateInput(AnnotationPayload payload) =>
        new(payload.PageIndex, payload.Kind, payload.PositionX, payload.PositionY, payload.Width, payload.Height,
            payload.Points, payload.Text, payload.Color, payload.TextStyle);

    private static AnnotationUpdateInput ToUpdateInput(AnnotationPayload payload) =>
        new(payload.PageIndex, payload.PositionX, payload.PositionY, payload.Width, payload.Height,
            payload.Points, payload.Text, payload.Color, payload.TextStyle);

    private static SyncJournalTarget MapTarget(SyncJournalTarget target, IReadOnlyDictionary<Guid, Guid> idMap) => target with
    {
        DocumentId = Map(target.DocumentId, idMap),
        ParentId = Map(target.ParentId, idMap),
        VersionId = Map(target.VersionId, idMap),
        AnnotationId = Map(target.AnnotationId, idMap),
        ChatMessageId = Map(target.ChatMessageId, idMap),
        ReferenceId = Map(target.ReferenceId, idMap),
        FieldDefinitionId = Map(target.FieldDefinitionId, idMap),
    };

    private static Guid? Map(Guid? id, IReadOnlyDictionary<Guid, Guid> idMap) =>
        id is { } value && idMap.TryGetValue(value, out var mapped) ? mapped : id;

    private static string? BaseFingerprint(SyncJournalEntry entry) =>
        entry.Base?.ItemFingerprint is { Length: > 0 } fingerprint ? fingerprint : null;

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
            refusal = Refused(InvalidEntry, exception.Message);
            return false;
        }
    }

    private static OfflineSyncItemOutcome Applied(Guid? documentId, Guid? serverEntityId, string? etag) =>
        new(OfflineSyncItemOutcomeKind.Applied, documentId, serverEntityId, etag);

    private static OfflineSyncItemOutcome Conflict(Guid? documentId, string? etag, OfflineSyncConflict conflict) =>
        new(OfflineSyncItemOutcomeKind.Conflicted, documentId, conflict.EntityId, etag,
            ConflictCode, "The item changed on the server since the offline base.", conflict);

    private static OfflineSyncItemOutcome Refused(ApiException exception) =>
        new(OfflineSyncItemOutcomeKind.Refused, ResultCode: exception.ErrorCode, Detail: exception.Message);

    private static OfflineSyncItemOutcome Refused(string code, string detail) =>
        new(OfflineSyncItemOutcomeKind.Refused, ResultCode: code, Detail: detail);

    private static string NormalizeSha(string? sha) => (sha ?? string.Empty).Trim().ToLowerInvariant();

    private static string Quote(Guid token) => $"\"{token}\"";
}
