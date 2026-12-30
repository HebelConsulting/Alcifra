using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcifra.Presentation;

namespace Alcifra.ApiClient.Offline;

public sealed partial class OfflineEditSession
{
    public async Task<OfflineEditOutcome> AddAnnotationAsync(
        Guid documentId, Guid versionId, AnnotationPayload payload, Guid? proposedId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanAnnotate, "annotate");
        await RequireNativeTargetAsync(versionId, cancellationToken);
        var annotationId = proposedId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        var existing = journal.LastOrDefault(e => e.Target.AnnotationId == annotationId
            && e.Operation is SyncOperationKind.AnnotationAdded or SyncOperationKind.AnnotationUpdated
            && e.Target.DocumentId == documentId && e.Target.VersionId == versionId);
        var dependencies = new List<Guid>();
        var localVersion = LocallyCreatedVersion(journal, documentId, versionId);
        if (localVersion is { } created)
        {
            dependencies.Add(created.IdempotencyKey);
        }

        if (existing is not null && existing.Operation == SyncOperationKind.AnnotationAdded)
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
                existing.Target, existing.Base ?? new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                payload, existing.Dependencies.Count > 0 ? null : dependencies, DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [existing.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
            new SyncJournalTarget(DocumentId: documentId, VersionId: versionId, AnnotationId: annotationId),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent), payload,
            dependencies.Count > 0 ? dependencies : DependenciesFor(journal, documentId), DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> UpdateAnnotationAsync(
        Guid documentId, Guid versionId, Guid annotationId, AnnotationPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var existing = journal.LastOrDefault(e => e.Target.AnnotationId == annotationId
            && e.Operation is SyncOperationKind.AnnotationAdded or SyncOperationKind.AnnotationUpdated
            && e.Target.DocumentId == documentId);
        if (existing is { Operation: SyncOperationKind.AnnotationAdded })
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.AnnotationAdded,
                existing.Target, existing.Base, payload, authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [existing.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanAnnotate, "edit annotations on");
        await RequireNativeTargetAsync(versionId, cancellationToken);
        var baseFingerprint = await _baseState.AnnotationFingerprintAsync(annotationId, cancellationToken);
        if (baseFingerprint == OfflineSyncFingerprint.Absent)
        {
            return await AddAnnotationAsync(documentId, versionId, payload, annotationId, cancellationToken);
        }

        if (existing is { Operation: SyncOperationKind.AnnotationUpdated })
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.AnnotationUpdated,
                existing.Target, existing.Base, payload, authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [existing.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.AnnotationUpdated,
            new SyncJournalTarget(DocumentId: documentId, VersionId: versionId, AnnotationId: annotationId),
            new SyncJournalBase(ItemFingerprint: baseFingerprint), payload,
            DependenciesFor(journal, documentId), DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> DeleteAnnotationAsync(
        Guid documentId, Guid versionId, Guid annotationId, CancellationToken cancellationToken = default)
    {
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var pendingAdded = journal.LastOrDefault(e => e.Target.AnnotationId == annotationId
            && e.Operation == SyncOperationKind.AnnotationAdded && e.Target.DocumentId == documentId);
        if (pendingAdded is not null)
        {
            var removed = await _store.EditJournalAsync(removeIdempotencyKeys: [pendingAdded.IdempotencyKey], cancellationToken: cancellationToken);
            return new OfflineEditOutcome(removed, []);
        }

        var pendingUpdated = journal.LastOrDefault(e => e.Target.AnnotationId == annotationId
            && e.Operation == SyncOperationKind.AnnotationUpdated && e.Target.DocumentId == documentId);
        var baseFingerprint = await _baseState.AnnotationFingerprintAsync(annotationId, cancellationToken);
        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanAnnotate, "delete annotations on");
        if (baseFingerprint == OfflineSyncFingerprint.Absent)
        {
            var removed = await _store.EditJournalAsync(
                removeIdempotencyKeys: pendingUpdated is null ? null : [pendingUpdated.IdempotencyKey],
                cancellationToken: cancellationToken);
            return new OfflineEditOutcome(removed, []);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.AnnotationDeleted,
            new SyncJournalTarget(DocumentId: documentId, VersionId: versionId, AnnotationId: annotationId),
            new SyncJournalBase(ItemFingerprint: baseFingerprint), new SyncEmptyPayload(), authoredAt: DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(
            removeIdempotencyKeys: pendingUpdated is null ? null : [pendingUpdated.IdempotencyKey],
            additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> AddChatMessageAsync(
        Guid documentId, string body, Guid? parentMessageId = null, Guid? proposedId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new OfflineEditException("A chat message needs text.");
        }

        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanSee, "comment on");
        var messageId = proposedId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        var dependencies = DependenciesFor(journal, documentId);
        if (parentMessageId is { } parent && LocallyAddedChat(journal, documentId, parent) is { } localParent)
        {
            dependencies.Add(localParent.IdempotencyKey);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
            new SyncJournalTarget(DocumentId: documentId, ChatMessageId: messageId),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
            new ChatMessagePayload(body, parentMessageId), dependencies.Distinct().ToList(), DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    /// <summary>
    /// Edits a locally held chat message (#2952, ADR 1251): a message added in this journal has its ADDED entry
    /// replaced; otherwise the base fingerprint from the snapshot is carried so the server can report a conflict if
    /// the server message changed meanwhile. Author-only and no time limit are the server's rules.
    /// </summary>
    public async Task<OfflineEditOutcome> EditChatMessageAsync(Guid documentId, Guid messageId, string body,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new OfflineEditException("A chat message needs text.");
        }

        var journal = await _store.ReadJournalAsync(cancellationToken);
        var pendingAdded = journal.LastOrDefault(e => e.Operation == SyncOperationKind.ChatMessageAdded
            && e.Target.DocumentId == documentId && e.Target.ChatMessageId == messageId);
        if (pendingAdded is not null)
        {
            var addedPayload = SyncJournal.PayloadOf<ChatMessagePayload>(pendingAdded);
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
                pendingAdded.Target, pendingAdded.Base ?? new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
                new ChatMessagePayload(body, addedPayload.ParentMessageId, DateTimeOffset.UtcNow), authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [pendingAdded.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanSee, "comment on");
        var baseFingerprint = await _baseState.ChatMessageFingerprintAsync(messageId, cancellationToken);
        if (baseFingerprint == OfflineSyncFingerprint.Absent)
        {
            throw new OfflineEditException("The chat message is not part of the offline snapshot.");
        }

        var pendingEdited = journal.LastOrDefault(e => e.Operation == SyncOperationKind.ChatMessageEdited
            && e.Target.DocumentId == documentId && e.Target.ChatMessageId == messageId);
        if (pendingEdited is not null)
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.ChatMessageEdited,
                pendingEdited.Target, pendingEdited.Base ?? new SyncJournalBase(ItemFingerprint: baseFingerprint),
                new ChatMessagePayload(body), authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [pendingEdited.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.ChatMessageEdited,
            new SyncJournalTarget(DocumentId: documentId, ChatMessageId: messageId),
            new SyncJournalBase(ItemFingerprint: baseFingerprint), new ChatMessagePayload(body),
            DependenciesFor(journal, documentId), DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> AddReferenceAsync(
        Guid folderId, Guid targetDocumentId, Guid? proposedId = null, CancellationToken cancellationToken = default)
    {
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(folderId, journal, cancellationToken);
        Require(capability, c => c.CanCreateSubItems, "place references in");
        if (LocallyCreated(journal, targetDocumentId) is { } targetCreation)
        {
            _ = targetCreation;
        }

        var referenceId = proposedId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        var baseFingerprint = await _baseState.ReferenceByTargetFingerprintAsync(folderId, targetDocumentId, cancellationToken);
        var dependencies = DependenciesFor(journal, folderId);
        if (LocallyCreated(journal, targetDocumentId) is { } createdTarget)
        {
            dependencies.Add(createdTarget.IdempotencyKey);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.ReferenceAdded,
            new SyncJournalTarget(DocumentId: folderId, ParentId: folderId, ReferenceId: referenceId),
            new SyncJournalBase(ItemFingerprint: baseFingerprint), new ReferencePayload(targetDocumentId),
            dependencies.Distinct().ToList(), DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> RemoveReferenceAsync(
        Guid folderId, Guid referenceId, CancellationToken cancellationToken = default)
    {
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var pendingAdd = journal.LastOrDefault(e => e.Operation == SyncOperationKind.ReferenceAdded
            && e.Target.ReferenceId == referenceId && (e.Target.ParentId ?? e.Target.DocumentId) == folderId);
        if (pendingAdd is not null)
        {
            var removed = await _store.EditJournalAsync(removeIdempotencyKeys: [pendingAdd.IdempotencyKey], cancellationToken: cancellationToken);
            return new OfflineEditOutcome(removed, []);
        }

        var capability = await CapabilityAsync(folderId, journal, cancellationToken);
        Require(capability, c => c.CanCreateSubItems, "remove references from");
        var baseFingerprint = await _baseState.ReferenceFingerprintAsync(folderId, referenceId, cancellationToken);
        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.ReferenceRemoved,
            new SyncJournalTarget(DocumentId: folderId, ParentId: folderId, ReferenceId: referenceId),
            new SyncJournalBase(ItemFingerprint: baseFingerprint), new SyncEmptyPayload(),
            DependenciesFor(journal, folderId), DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> EmbedAnnotationsAsync(
        Guid documentId, byte[] basePdf, IReadOnlyList<AnnotationsClient.AnnotationInfo> annotations,
        string? fileExtension = null, DateOnly? documentDate = null, TimeOnly? documentTime = null,
        string? comment = null, Guid? proposedVersionId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(basePdf);
        ArgumentNullException.ThrowIfNull(annotations);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanEditContent, "add a version to");
        var dependencies = new List<Guid>();
        if (LocallyCreated(journal, documentId) is { } creation)
        {
            dependencies.Add(creation.IdempotencyKey);
        }

        var baseState = VersionBase(journal, documentId).Base;
        var entry = await OfflineAnnotationEmbedding.AppendEmbeddedVersionAsync(
            _store, _baseState, documentId, basePdf, annotations, fileExtension, documentDate, documentTime, comment,
            proposedVersionId, Guid.NewGuid(), dependencies.Count > 0 ? null : null, DateTimeOffset.UtcNow, cancellationToken);
        var updated = await _store.ReadJournalAsync(cancellationToken);
        return Outcome(updated, [entry.IdempotencyKey]);
    }

    // ---- internal coalescing helpers ---------------------------------------------------------------

    private async Task<OfflineEditOutcome> RenameInternalAsync(
        Guid documentId, string newName, IReadOnlyList<SyncJournalEntry> journal, CancellationToken cancellationToken)
    {
        var creation = LocallyCreated(journal, documentId);
        if (creation is { } created)
        {
            var payload = ChangeCreationName(created, newName);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [created.IdempotencyKey] = payload },
                cancellationToken: cancellationToken);
            return Outcome(updated, payload);
        }

        Require(await CapabilityAsync(documentId, journal, cancellationToken), c => c.CanEditIndexData, "rename");
        var baseState = RequireEtag(documentId);
        var existing = journal.LastOrDefault(e => e.Operation == SyncOperationKind.Rename && e.Target.DocumentId == documentId);
        if (existing is not null)
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.Rename, existing.Target,
                existing.Base, new RenamePayload(newName), authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [existing.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: documentId), baseState, new RenamePayload(newName),
            authoredAt: DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    private async Task<OfflineEditOutcome> SetIndexFieldInternalAsync(
        Guid documentId, Guid fieldDefinitionId, IReadOnlyList<string> values, IReadOnlyList<SyncJournalEntry> journal,
        CancellationToken cancellationToken)
    {
        Require(await CapabilityAsync(documentId, journal, cancellationToken), c => c.CanEditIndexData, "edit index data on");
        var baseFingerprint = await _baseState.IndexFieldFingerprintAsync(documentId, fieldDefinitionId, cancellationToken);
        var desiredFingerprint = OfflineSyncFingerprint.IndexField(values);
        var existing = journal.LastOrDefault(e => e.Operation == SyncOperationKind.IndexFieldSet
            && e.Target.DocumentId == documentId && e.Target.FieldDefinitionId == fieldDefinitionId);
        if (existing is null && desiredFingerprint == baseFingerprint)
        {
            return new OfflineEditOutcome(journal, []);
        }

        if (existing is not null && desiredFingerprint == baseFingerprint)
        {
            var removed = await _store.EditJournalAsync(removeIdempotencyKeys: [existing.IdempotencyKey], cancellationToken: cancellationToken);
            return new OfflineEditOutcome(removed, []);
        }

        if (existing is not null)
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                existing.Target, existing.Base ?? new SyncJournalBase(ItemFingerprint: baseFingerprint),
                new IndexFieldPayload(values), authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [existing.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
            new SyncJournalTarget(DocumentId: documentId, FieldDefinitionId: fieldDefinitionId),
            new SyncJournalBase(ItemFingerprint: baseFingerprint), new IndexFieldPayload(values),
            DependenciesFor(journal, documentId), DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    private async Task<OfflineEditOutcome> SetTagsInternalAsync(
        Guid documentId, IReadOnlySet<string> desired, IReadOnlyList<SyncJournalEntry> journal,
        OfflineWorkingSnapshot snapshot, CancellationToken cancellationToken)
    {
        Require(await CapabilityAsync(documentId, journal, cancellationToken), c => c.CanEditIndexData, "edit tags on");
        var current = await TagsOfAsync(snapshot, documentId, cancellationToken);
        var baseTags = await BaseTagsAsync(documentId, cancellationToken);
        var removals = new HashSet<Guid>();
        var additions = new List<SyncJournalEditEntry>();
        foreach (var tag in desired.Except(current))
        {
            var pendingRemove = journal.LastOrDefault(e => e.Operation == SyncOperationKind.TagRemoved
                && e.Target.DocumentId == documentId && string.Equals(OfflineSyncFingerprint.NormalizeTag(
                    SyncJournal.PayloadOf<TagPayload>(e).Tag), tag, StringComparison.Ordinal));
            if (baseTags.Contains(tag) && pendingRemove is not null)
            {
                removals.Add(pendingRemove.IdempotencyKey);
                continue;
            }

            if (journal.Any(e => e.Operation == SyncOperationKind.TagAdded && e.Target.DocumentId == documentId
                && string.Equals(OfflineSyncFingerprint.NormalizeTag(SyncJournal.PayloadOf<TagPayload>(e).Tag), tag, StringComparison.Ordinal)))
            {
                continue;
            }

            additions.Add(SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: documentId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(baseTags.Contains(tag), tag)),
                new TagPayload(tag), DependenciesFor(journal, documentId), DateTimeOffset.UtcNow));
        }

        foreach (var tag in current.Except(desired))
        {
            var pendingAdd = journal.LastOrDefault(e => e.Operation == SyncOperationKind.TagAdded
                && e.Target.DocumentId == documentId && string.Equals(OfflineSyncFingerprint.NormalizeTag(
                    SyncJournal.PayloadOf<TagPayload>(e).Tag), tag, StringComparison.Ordinal));
            if (!baseTags.Contains(tag) && pendingAdd is not null)
            {
                removals.Add(pendingAdd.IdempotencyKey);
                continue;
            }

            if (journal.Any(e => e.Operation == SyncOperationKind.TagRemoved && e.Target.DocumentId == documentId
                && string.Equals(OfflineSyncFingerprint.NormalizeTag(SyncJournal.PayloadOf<TagPayload>(e).Tag), tag, StringComparison.Ordinal)))
            {
                continue;
            }

            additions.Add(SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.TagRemoved,
                new SyncJournalTarget(DocumentId: documentId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(baseTags.Contains(tag), tag)),
                new TagPayload(tag), DependenciesFor(journal, documentId), DateTimeOffset.UtcNow));
        }

        var updated = await _store.EditJournalAsync(
            removeIdempotencyKeys: removals.Count > 0 ? removals : null,
            additions: additions.Count > 0 ? additions : null,
            cancellationToken: cancellationToken);
        return Outcome(updated, [.. additions.Select(a => a.IdempotencyKey)]);
    }

    private OfflineEditOutcome Outcome(IReadOnlyList<SyncJournalEntry> journal, IEnumerable<Guid> keys)
    {
        var wanted = keys.ToHashSet();
        return new OfflineEditOutcome(journal, [.. journal.Where(e => wanted.Contains(e.IdempotencyKey))]);
    }

    private OfflineEditOutcome Outcome(IReadOnlyList<SyncJournalEntry> journal, SyncJournalEditEntry edit) =>
        Outcome(journal, [edit.IdempotencyKey]);

    private (SyncJournalBase? Base, SyncJournalEntry? Previous) VersionBase(IReadOnlyList<SyncJournalEntry> journal, Guid documentId)
    {
        var previous = journal.LastOrDefault(e => e.Operation == SyncOperationKind.NewVersion && e.Target.DocumentId == documentId);
        if (previous is { } prior)
        {
            var payload = SyncJournal.PayloadOf<NewVersionPayload>(prior);
            return (new SyncJournalBase(prior.Base?.DocumentEtag, prior.Target.VersionId, payload.Sha256), prior);
        }

        var creation = LocallyCreated(journal, documentId);
        if (creation is { Operation: SyncOperationKind.NewDocument } newDocument)
        {
            var payload = SyncJournal.PayloadOf<NewDocumentPayload>(newDocument);
            return payload.Sha256 is { Length: > 0 }
                ? (new SyncJournalBase(null, newDocument.Target.VersionId, payload.Sha256), null)
                : (new SyncJournalBase(), null);
        }

        return (_baseState.DocumentVersionBase(documentId), null);
    }

    private SyncJournalBase? RequireEtag(Guid documentId)
    {
        var etag = _baseState.DocumentEtag(documentId);
        if (etag is not { Length: > 0 })
        {
            throw new OfflineEditException(
                "The offline copy carries no base ETag for this document; export the archive again before editing it offline.");
        }

        return new SyncJournalBase(DocumentEtag: etag);
    }

    private async Task<SyncCapability?> CapabilityAsync(Guid documentId, IReadOnlyList<SyncJournalEntry> journal, CancellationToken cancellationToken)
    {
        var own = _baseState.Metadata.CapabilityFor(documentId);
        if (own is not null)
        {
            return own;
        }

        var creation = LocallyCreated(journal, documentId);
        if (creation?.Target.ParentId is { } parentId)
        {
            return await CapabilityAsync(parentId, journal, cancellationToken);
        }

        var snapshot = await SnapshotAsync(cancellationToken);
        if (await ParentOfAsync(snapshot, documentId, cancellationToken) is { } fromSnapshot)
        {
            return await CapabilityAsync(fromSnapshot, journal, cancellationToken);
        }

        return null;
    }

    // ADR 1268: annotations apply only where the overlay sits on the document's own pages (PDF and image originals);
    // a converted preview's existing marks are read-only offline too. The version's extension lives in the working
    // snapshot's versions table (base + pending journal).
    private async Task RequireNativeTargetAsync(Guid versionId, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(cancellationToken);
        if (await VersionExtensionAsync(snapshot, versionId, cancellationToken) is { } extension
            && NativeAnnotations.AppliesToExtension(extension))
        {
            return;
        }

        throw new OfflineEditException("Annotations apply only to PDF and image originals, not to a converted preview.");
    }

    private static async Task<string?> VersionExtensionAsync(OfflineWorkingSnapshot snapshot, Guid versionId, CancellationToken cancellationToken)
    {
        if (await snapshot.ReadAsync("tree/versions.jsonl", cancellationToken) is not { } bytes)
        {
            return null;
        }

        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var row = JsonDocument.Parse(line);
            var r = row.RootElement;
            if (r.TryGetProperty("id", out var id) && id.TryGetGuid(out var vid) && vid == versionId)
            {
                return r.TryGetProperty("fileExtension", out var ext) && ext.ValueKind == JsonValueKind.String ? ext.GetString() : null;
            }
        }

        return null;
    }

    private static void Require(SyncCapability? capability, Func<SyncCapability, bool> allowed, string action)
    {
        if (capability is null || !allowed(capability))
        {
            throw new OfflineEditException($"This offline copy does not allow you to {action} this item (its rights snapshot does not grant it).");
        }
    }

    private static void RequireName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new OfflineEditException("A name is required.");
        }
    }

    private static SyncJournalEntry? LocallyCreated(IReadOnlyList<SyncJournalEntry> journal, Guid documentId) =>
        journal.LastOrDefault(e => e.Operation is SyncOperationKind.NewDocument or SyncOperationKind.NewFolder
            && e.Target.DocumentId == documentId);

    private static SyncJournalEntry? LocallyCreatedVersion(IReadOnlyList<SyncJournalEntry> journal, Guid documentId, Guid versionId) =>
        journal.LastOrDefault(e => e.Target.DocumentId == documentId
            && (e.Operation == SyncOperationKind.NewDocument && e.Target.VersionId == versionId
                || e.Operation == SyncOperationKind.NewVersion && e.Target.VersionId == versionId)
            || e.Operation is SyncOperationKind.NewDocument or SyncOperationKind.NewFolder && e.Target.DocumentId == documentId
                && e.Target.VersionId == versionId);

    private static SyncJournalEntry? LocallyAddedChat(IReadOnlyList<SyncJournalEntry> journal, Guid documentId, Guid messageId) =>
        journal.LastOrDefault(e => e.Operation == SyncOperationKind.ChatMessageAdded
            && e.Target.DocumentId == documentId && e.Target.ChatMessageId == messageId);

    private static List<Guid> DependenciesFor(IReadOnlyList<SyncJournalEntry> journal, Guid documentId)
    {
        var dependencies = new List<Guid>();
        if (LocallyCreated(journal, documentId) is { } creation)
        {
            dependencies.Add(creation.IdempotencyKey);
        }

        foreach (var entry in journal.Where(e => e.Target.DocumentId == documentId && e.Operation is SyncOperationKind.NewDocument or SyncOperationKind.NewVersion))
        {
            if (entry.Target.VersionId is not null && entry.Target.DocumentId == documentId)
            {
                dependencies.Add(entry.IdempotencyKey);
            }
        }

        return dependencies.Distinct().ToList();
    }

    private static SyncJournalEditEntry ChangeCreationName(SyncJournalEntry creation, string name) =>
        creation.Operation switch
        {
            SyncOperationKind.NewDocument => SyncJournalEditEntry.Create(creation.IdempotencyKey, creation.Operation,
                creation.Target, creation.Base,
                SyncJournal.PayloadOf<NewDocumentPayload>(creation) with { Name = name },
                authoredAt: creation.AuthoredAt),
            SyncOperationKind.NewFolder => SyncJournalEditEntry.Create(creation.IdempotencyKey, creation.Operation,
                creation.Target, creation.Base,
                SyncJournal.PayloadOf<NewFolderPayload>(creation) with { Name = name },
                authoredAt: creation.AuthoredAt),
            _ => throw new OfflineEditException("Only locally created items can have a creation payload updated."),
        };

    private static SyncJournalEditEntry ChangeCreationParent(SyncJournalEntry creation, Guid parentId) =>
        SyncJournalEditEntry.Create(creation.IdempotencyKey, creation.Operation,
            creation.Target with { ParentId = parentId }, creation.Base, creation.Payload!.Value,
            authoredAt: creation.AuthoredAt);

    private static string NormalizeExtension(string extension, Guid documentId)
    {
        var value = string.IsNullOrWhiteSpace(extension) ? string.Empty : extension.Trim();
        if (value.Length > 0 && !value.StartsWith('.'))
        {
            value = "." + value;
        }

        if (value.Length == 0)
        {
            throw new OfflineEditException($"A version of {documentId} needs a file extension.");
        }

        return value;
    }

    private async Task<IReadOnlySet<Guid>> SubtreeIdsAsync(OfflineWorkingSnapshot snapshot, Guid root, CancellationToken cancellationToken)
    {
        var docs = await ReadRowsAsync(snapshot, "tree/documents.jsonl", cancellationToken);
        var ids = new HashSet<Guid> { root };
        var expanded = true;
        while (expanded)
        {
            expanded = false;
            foreach (var row in docs)
            {
                if (GuidOf(row, "parentId") is { } parent && ids.Contains(parent) && ids.Add(GuidOf(row, "id")))
                {
                    expanded = true;
                }
            }
        }

        return ids;
    }

    private static bool TargetsAny(SyncJournalEntry entry, IReadOnlySet<Guid> ids) =>
        (entry.Target.DocumentId is { } doc && ids.Contains(doc))
        || (entry.Target.ParentId is { } parent && ids.Contains(parent));

    private static bool DependsOn(SyncJournalEntry entry, IReadOnlyList<SyncJournalEntry> journal, IReadOnlySet<Guid> removedDocs)
    {
        var removed = journal.Where(e => TargetsAny(e, removedDocs)).Select(e => e.Sequence).ToHashSet();
        return entry.Dependencies.Any(removed.Contains);
    }

    private async Task<string?> NameOfAsync(OfflineWorkingSnapshot snapshot, Guid documentId, CancellationToken cancellationToken) =>
        (await ReadRowsAsync(snapshot, "tree/documents.jsonl", cancellationToken))
        .FirstOrDefault(r => GuidOf(r, "id") == documentId) is { } row ? Str(row, "name") : null;

    private async Task<Guid?> ParentOfAsync(OfflineWorkingSnapshot snapshot, Guid documentId, CancellationToken cancellationToken) =>
        (await ReadRowsAsync(snapshot, "tree/documents.jsonl", cancellationToken))
        .FirstOrDefault(r => GuidOf(r, "id") == documentId) is { } row && GuidOf(row, "parentId") is { } parent && parent != Guid.Empty
            ? parent
            : null;

    private async Task<IReadOnlyList<string>> FieldValuesAsync(
        OfflineWorkingSnapshot snapshot, Guid documentId, Guid fieldDefinitionId, CancellationToken cancellationToken) =>
        [.. (await ReadRowsAsync(snapshot, "tree/index-data.jsonl", cancellationToken))
            .Where(r => GuidOf(r, "documentId") == documentId && GuidOf(r, "fieldDefinitionId") == fieldDefinitionId)
            .OrderBy(r => Int(r, "ordinal")).Select(r => Str(r, "value") ?? string.Empty)];

    private static async Task<HashSet<string>> TagsOfAsync(
        OfflineWorkingSnapshot snapshot, Guid documentId, CancellationToken cancellationToken) =>
        [.. (await ReadRowsAsync(snapshot, OfflineExportFiles.DocumentTagsPath, cancellationToken))
            .Where(r => GuidOf(r, "documentId") == documentId)
            .Select(r => Str(r, "tag")).OfType<string>().Where(t => t.Length > 0)];

    private async Task<HashSet<string>> BaseTagsAsync(Guid documentId, CancellationToken cancellationToken) =>
        [.. (await ReadRowsAsync(_baseState.Storage, OfflineExportFiles.DocumentTagsPath, cancellationToken))
            .Where(r => GuidOf(r, "documentId") == documentId)
            .Select(r => Str(r, "tag")).OfType<string>().Where(t => t.Length > 0)];

    private static async Task<List<JsonObject>> ReadRowsAsync(IArchiveStorage storage, string path, CancellationToken cancellationToken)
    {
        var rows = new List<JsonObject>();
        foreach (var line in await ReadLinesTextAsync(storage, path, cancellationToken))
        {
            if (JsonNode.Parse(line) is JsonObject obj)
            {
                rows.Add(obj);
            }
        }

        return rows;
    }

    private static async Task<IReadOnlyList<string>> ReadLinesAsync(IArchiveStorage storage, string path, CancellationToken cancellationToken)
    {
        var rows = new List<string>();
        foreach (var line in await ReadLinesTextAsync(storage, path, cancellationToken))
        {
            rows.Add(line);
        }

        return rows;
    }

    private static async Task<IReadOnlyList<string>> ReadLinesTextAsync(IArchiveStorage storage, string path, CancellationToken cancellationToken)
    {
        if (await storage.ReadAsync(path, cancellationToken) is not { Length: > 0 } bytes)
        {
            return [];
        }

        var text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');
        return [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private static List<JsonObject>? RowsFrom(IReadOnlyList<string> lines) =>
        [.. lines.Select(line => JsonNode.Parse(line)).OfType<JsonObject>()];

    private static Guid GuidOf(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : Guid.Empty;

    private static string? Str(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) ? text : null;

    private static int Int(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<int>(out var number) ? number : 0;
}
