using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>One selected duplicate-merge item that cannot be merged into the existing document, with the reason.</summary>
public sealed record OfflineDuplicateMergeDisabled(Guid EntryIdempotencyKey, SyncOperationKind Operation, string Reason);

/// <summary>The result of applying a duplicate merge to the local working store (ADR 1230 slice 5).</summary>
public sealed record OfflineDuplicateMergePlan(
    IReadOnlyList<SyncJournalEntry> Journal,
    IReadOnlyList<SyncJournalEntry> MergedEntries,
    IReadOnlyList<Guid> DiscardedKeys,
    IReadOnlyList<OfflineDuplicateMergeDisabled> Disabled);

/// <summary>
/// Duplicate-content merge into an existing candidate document (ADR 1230 slice 5). The conflicted NewDocument is
/// discarded as a new document; only the explicitly selected dependant items are translated onto the candidate
/// using existing journal operations and re-based to the candidate's current state: same-mask fields (mapped by
/// field name), annotations (on the candidate's current version, or on a local version merged with it), chat,
/// tags, references, and local versions not already on the candidate. The candidate keeps its name, mask and place.
/// Unsupported selected items are reported in <see cref="OfflineDuplicateMergePlan.Disabled"/>; unselected items
/// survive, retargeted where a later apply can still resolve them.
/// </summary>
public static class OfflineDuplicateMerge
{
    public static async Task<OfflineDuplicateMergePlan> ApplyAsync(
        OfflineWorkingStore store,
        OfflineSyncBaseState baseState,
        Guid conflictedEntryKey,
        OfflineSyncConflict conflict,
        OfflineDuplicateCandidateState candidate,
        IReadOnlyCollection<Guid> selectedEntryKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(baseState);
        ArgumentNullException.ThrowIfNull(conflict);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(selectedEntryKeys);

        if (conflict.Kind != "content" || conflict.Duplicates is not { Count: > 0 } duplicates
            || !duplicates.Any(d => d.Id == candidate.DocumentId))
        {
            throw new OfflineSyncResolutionException(
                "The conflict carries no duplicate candidate matching the selected existing document.");
        }

        var journal = await store.ReadJournalAsync(cancellationToken);
        var source = journal.SingleOrDefault(e => e.IdempotencyKey == conflictedEntryKey)
            ?? throw new OfflineSyncResolutionException($"The journal has no pending entry with idempotency key {conflictedEntryKey}.");
        if (source.Operation != SyncOperationKind.NewDocument)
        {
            throw new OfflineSyncResolutionException(
                "Duplicate merge applies to a conflicted new-document entry; a new version is filed anyway or discarded.");
        }

        var sourcePayload = Payload<NewDocumentPayload>(source);
        var proposedDocumentId = source.Target.DocumentId
            ?? throw new OfflineSyncResolutionException("The conflicted new-document entry names no proposed document id.");
        var proposedInitialVersionId = sourcePayload.Sha256 is { Length: > 0 } ? source.Target.VersionId : null;

        var localMask = sourcePayload.MaskVersionId is { } maskVersionId
            ? await baseState.MaskForVersionAsync(maskVersionId, cancellationToken)
            : null;
        var sameMask = localMask is not null && localMask.MaskId == candidate.MaskId;
        var localFieldNames = localMask?.FieldNamesByDefinition ?? new Dictionary<Guid, string>();

        var selected = selectedEntryKeys.ToHashSet();
        foreach (var key in selected)
        {
            if (journal.All(e => e.IdempotencyKey != key))
            {
                throw new OfflineSyncResolutionException($"The selected merge item {key} is not in the pending journal.");
            }
        }

        var replacements = new Dictionary<Guid, SyncJournalEditEntry>();
        var mergedKeys = new HashSet<Guid>();
        var disabled = new List<OfflineDuplicateMergeDisabled>();
        var disabledKeys = new HashSet<Guid>();

        void Disable(SyncJournalEntry entry, string reason)
        {
            disabled.Add(new OfflineDuplicateMergeDisabled(entry.IdempotencyKey, entry.Operation, reason));
            disabledKeys.Add(entry.IdempotencyKey);
        }

        void Replace(SyncJournalEntry entry, SyncOperationKind operation, SyncJournalTarget target,
            SyncJournalBase? baseExpectations, JsonElement payload, bool merged = true)
        {
            var edit = new SyncJournalEditEntry(
                Guid.NewGuid(), operation, target, baseExpectations, payload, AuthoredAt: entry.AuthoredAt);
            replacements[entry.IdempotencyKey] = edit;
            if (merged)
            {
                mergedKeys.Add(edit.IdempotencyKey);
            }
        }

        // Local versions targeting the new document: a selected one becomes the next version of the candidate, with
        // its base chained from the candidate's current version (then from the previous merged local version).
        var localVersions = journal
            .Where(e => e.Operation == SyncOperationKind.NewVersion && e.Target.DocumentId == proposedDocumentId)
            .OrderBy(e => e.Sequence)
            .ToList();
        var localVersionKeysByProposedId = new Dictionary<Guid, Guid>();
        foreach (var version in localVersions)
        {
            if (version.Target.VersionId is { } proposedVersion)
            {
                localVersionKeysByProposedId[proposedVersion] = version.IdempotencyKey;
            }
        }

        var predecessorVersionId = candidate.CurrentVersionId;
        var predecessorSha = candidate.CurrentVersionSha256;
        var proposedVersionByEntryKey = new Dictionary<Guid, Guid>();
        foreach (var version in localVersions)
        {
            var payload = Payload<NewVersionPayload>(version);
            if (!selected.Contains(version.IdempotencyKey))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(candidate.CurrentVersionSha256)
                && string.Equals(payload.Sha256, candidate.CurrentVersionSha256, StringComparison.OrdinalIgnoreCase))
            {
                Disable(version, "This version's content is already the existing document's current version.");
                continue;
            }

            if (predecessorVersionId is null || string.IsNullOrEmpty(predecessorSha))
            {
                Disable(version, "The existing document has no current version to base the local version on.");
                continue;
            }

            var baseStateForVersion = new SyncJournalBase(version.Base?.DocumentEtag, predecessorVersionId, predecessorSha);
            Replace(version, version.Operation,
                version.Target with { DocumentId = candidate.DocumentId },
                baseStateForVersion, version.Payload!.Value);
            if (version.Target.VersionId is { } proposedVersionId)
            {
                proposedVersionByEntryKey[version.IdempotencyKey] = proposedVersionId;
            }

            predecessorVersionId = version.Target.VersionId;
            predecessorSha = payload.Sha256;
        }

        // Annotation base state expected after the local annotation operations that came before each entry.
        var expectedAnnotationState = new Dictionary<Guid, string>();
        string ExpectedAnnotationState(Guid annotationId) =>
            expectedAnnotationState.TryGetValue(annotationId, out var fingerprint) ? fingerprint : OfflineSyncFingerprint.Absent;
        void AdvanceAnnotationState(SyncJournalEntry entry)
        {
            if (entry.Target.AnnotationId is not { } annotationId)
            {
                return;
            }

            switch (entry.Operation)
            {
                case SyncOperationKind.AnnotationAdded:
                case SyncOperationKind.AnnotationUpdated:
                    expectedAnnotationState[annotationId] = OfflineSyncFingerprint.Annotation(Payload<AnnotationPayload>(entry));
                    break;
                case SyncOperationKind.AnnotationDeleted:
                    expectedAnnotationState[annotationId] = OfflineSyncFingerprint.Absent;
                    break;
            }
        }

        foreach (var entry in journal.OrderBy(e => e.Sequence))
        {
            var beforeState = entry.Target.AnnotationId is { } annotationId ? ExpectedAnnotationState(annotationId) : OfflineSyncFingerprint.Absent;
            if (entry.IdempotencyKey == source.IdempotencyKey)
            {
                AdvanceAnnotationState(entry);
                continue;
            }

            var isSelected = selected.Contains(entry.IdempotencyKey);
            if (isSelected)
            {
                AdvanceAnnotationState(entry);
            }
            if (entry.Operation == SyncOperationKind.NewVersion && entry.Target.DocumentId == proposedDocumentId)
            {
                if (isSelected && !disabledKeys.Contains(entry.IdempotencyKey) && !replacements.ContainsKey(entry.IdempotencyKey))
                {
                    Disable(entry, "This version was not merged; select the local version it belongs to or discard it.");
                }

                continue;
            }

            if (!isSelected)
            {
                continue;
            }

            switch (entry.Operation)
            {
                case SyncOperationKind.TagAdded:
                case SyncOperationKind.TagRemoved:
                    {
                        if (entry.Target.DocumentId != proposedDocumentId)
                        {
                            Disable(entry, "The tag entry does not target the locally created document.");
                            break;
                        }

                        var tag = Payload<TagPayload>(entry).Tag;
                        var normalized = OfflineSyncFingerprint.NormalizeTag(tag);
                        if (normalized.Length == 0)
                        {
                            Disable(entry, "The tag is not valid.");
                            break;
                        }

                        Replace(entry, entry.Operation, entry.Target with { DocumentId = candidate.DocumentId },
                            WithFingerprint(entry.Base, OfflineSyncFingerprint.Tag(candidate.Tags.Contains(normalized), normalized)),
                            entry.Payload!.Value);
                        break;
                    }

                case SyncOperationKind.IndexFieldSet:
                    {
                        if (entry.Target.DocumentId != proposedDocumentId)
                        {
                            Disable(entry, "The index-field entry does not target the locally created document.");
                            break;
                        }

                        if (!sameMask)
                        {
                            Disable(entry, "The existing document wears a different mask; only same-mask fields merge.");
                            break;
                        }

                        if (entry.Target.FieldDefinitionId is not { } localFieldId
                            || !localFieldNames.TryGetValue(localFieldId, out var fieldName))
                        {
                            Disable(entry, "The field definition is not part of the local document's mask.");
                            break;
                        }

                        if (!candidate.FieldDefinitionIdsByName.TryGetValue(fieldName, out var candidateFieldId))
                        {
                            Disable(entry, $"The existing document's mask has no field named '{fieldName}'.");
                            break;
                        }

                        var currentValues = candidate.FieldValuesByName.TryGetValue(fieldName, out var values) ? values : [];
                        Replace(entry, entry.Operation,
                            entry.Target with { DocumentId = candidate.DocumentId, FieldDefinitionId = candidateFieldId },
                            WithFingerprint(entry.Base, OfflineSyncFingerprint.IndexField(currentValues)),
                            entry.Payload!.Value);
                        break;
                    }

                case SyncOperationKind.AnnotationAdded:
                case SyncOperationKind.AnnotationUpdated:
                case SyncOperationKind.AnnotationDeleted:
                    {
                        if (entry.Target.DocumentId != proposedDocumentId || entry.Target.VersionId is not { } localVersionId)
                        {
                            Disable(entry, "The annotation entry does not target the locally created document's version.");
                            break;
                        }

                        Guid mappedVersionId;
                        if (localVersionId == proposedInitialVersionId)
                        {
                            if (candidate.CurrentVersionId is not { } currentVersionId)
                            {
                                Disable(entry, "The existing document has no current version to carry the annotation.");
                                break;
                            }

                            mappedVersionId = currentVersionId;
                        }
                        else if (localVersionKeysByProposedId.TryGetValue(localVersionId, out var versionEntryKey))
                        {
                            if (!proposedVersionByEntryKey.Keys.Contains(versionEntryKey))
                            {
                                Disable(entry, "Merge the local version this annotation belongs to first.");
                                break;
                            }

                            mappedVersionId = localVersionId;
                        }
                        else
                        {
                            mappedVersionId = localVersionId;
                        }

                        Replace(entry, entry.Operation,
                            entry.Target with { DocumentId = candidate.DocumentId, VersionId = mappedVersionId },
                            WithFingerprint(entry.Base, beforeState),
                            entry.Payload!.Value);
                        break;
                    }

                case SyncOperationKind.ChatMessageAdded:
                    {
                        if (entry.Target.DocumentId != proposedDocumentId)
                        {
                            Disable(entry, "The chat entry does not target the locally created document.");
                            break;
                        }

                        Replace(entry, entry.Operation, entry.Target with { DocumentId = candidate.DocumentId },
                            WithFingerprint(entry.Base, OfflineSyncFingerprint.Absent), entry.Payload!.Value);
                        break;
                    }

                case SyncOperationKind.ReferenceAdded:
                    {
                        var payload = Payload<ReferencePayload>(entry);
                        var parentId = entry.Target.ParentId ?? entry.Target.DocumentId;
                        if (parentId == proposedDocumentId)
                        {
                            Disable(entry, "References placed in the locally created document cannot be moved onto the existing document.");
                            break;
                        }

                        var target = entry.Target with
                        {
                            DocumentId = entry.Target.DocumentId == proposedDocumentId ? candidate.DocumentId : entry.Target.DocumentId,
                            ParentId = entry.Target.ParentId == proposedDocumentId ? candidate.DocumentId : entry.Target.ParentId,
                        };
                        var newPayload = payload.TargetDocumentId == proposedDocumentId
                            ? new ReferencePayload(candidate.DocumentId)
                            : payload;
                        Replace(entry, entry.Operation, target,
                            WithFingerprint(entry.Base, OfflineSyncFingerprint.Absent), Serialize(newPayload));
                        break;
                    }

                case SyncOperationKind.Rename:
                case SyncOperationKind.Move:
                case SyncOperationKind.Delete:
                    if (entry.Target.DocumentId == proposedDocumentId)
                    {
                        Disable(entry, entry.Operation switch
                        {
                            SyncOperationKind.Rename => "The existing document keeps its name.",
                            SyncOperationKind.Move => "The existing document keeps its place.",
                            _ => "Deleting the local document is not a duplicate-merge item.",
                        });
                    }
                    else
                    {
                        Disable(entry, $"Operation '{entry.Operation}' is not a duplicate-merge item.");
                    }

                    break;

                case SyncOperationKind.NewDocument:
                case SyncOperationKind.NewFolder:
                    Disable(entry, "Child documents and folders are not merged into the existing document.");
                    break;

                default:
                    Disable(entry, $"Operation '{entry.Operation}' is not a duplicate-merge item.");
                    break;
            }
        }

        // Entries that stay pending but named the document/version that is not created are retargeted to the
        // candidate where that is meaningful; renames/moves/deletes and children are left for an explicit discard.
        foreach (var entry in journal)
        {
            if (entry.IdempotencyKey == source.IdempotencyKey || replacements.ContainsKey(entry.IdempotencyKey)
                || disabledKeys.Contains(entry.IdempotencyKey))
            {
                continue;
            }

            if (Retarget(entry, proposedDocumentId, proposedInitialVersionId, candidate) is { } retargeted)
            {
                Replace(entry, retargeted.Operation, retargeted.Target, retargeted.Base, retargeted.Payload!.Value, merged: false);
            }
        }

        var edited = await store.EditJournalAsync(
            removeIdempotencyKeys: [source.IdempotencyKey],
            replacements: replacements,
            cancellationToken: cancellationToken);
        return new OfflineDuplicateMergePlan(
            edited,
            [.. edited.Where(e => mergedKeys.Contains(e.IdempotencyKey))],
            [source.IdempotencyKey],
            disabled);
    }

    private static SyncJournalEntry? Retarget(
        SyncJournalEntry entry, Guid proposedDocumentId, Guid? proposedInitialVersionId, OfflineDuplicateCandidateState candidate)
    {
        if (entry.Operation is SyncOperationKind.Rename or SyncOperationKind.Move or SyncOperationKind.Delete
            or SyncOperationKind.NewDocument or SyncOperationKind.NewFolder)
        {
            return null;
        }

        var changed = false;
        var target = entry.Target;
        if (target.DocumentId == proposedDocumentId)
        {
            target = target with { DocumentId = candidate.DocumentId };
            changed = true;
        }

        if (target.ParentId == proposedDocumentId && entry.Operation is SyncOperationKind.ReferenceAdded or SyncOperationKind.ReferenceRemoved)
        {
            return null;
        }

        if (target.ParentId == proposedDocumentId)
        {
            target = target with { ParentId = candidate.DocumentId };
            changed = true;
        }

        if (target.VersionId is { } versionId && versionId == proposedInitialVersionId
            && candidate.CurrentVersionId is { } currentVersionId)
        {
            target = target with { VersionId = currentVersionId };
            changed = true;
        }

        JsonElement payload = entry.Payload!.Value;
        if (entry.Operation == SyncOperationKind.ReferenceAdded
            && PayloadOrNull<ReferencePayload>(entry) is { } reference
            && reference.TargetDocumentId == proposedDocumentId)
        {
            payload = Serialize(new ReferencePayload(candidate.DocumentId));
            changed = true;
        }
        return changed ? entry with { Target = target, Payload = payload } : null;
    }

    private static SyncJournalBase WithFingerprint(SyncJournalBase? existing, string fingerprint) =>
        new(existing?.DocumentEtag, existing?.VersionId, existing?.Sha256, fingerprint);

    private static JsonElement Serialize<TPayload>(TPayload payload) where TPayload : notnull =>
        JsonSerializer.SerializeToElement(payload, SyncJson.Options);

    private static T Payload<T>(SyncJournalEntry entry)
    {
        try
        {
            return SyncJournal.PayloadOf<T>(entry);
        }
        catch (SyncException exception)
        {
            throw new OfflineSyncResolutionException($"Journal entry {entry.Sequence} has no {typeof(T).Name} payload.", exception);
        }
    }

    private static T? PayloadOrNull<T>(SyncJournalEntry entry)
    {
        try
        {
            return SyncJournal.PayloadOf<T>(entry);
        }
        catch (SyncException)
        {
            return default;
        }
    }
}
