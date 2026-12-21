using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Resolves one conflicted or refused offline journal entry locally (ADR 1230 slice 5). A resolution rewrites the
/// pending journal entry (or discards it) so the next signed batch is re-submitted through the existing server
/// operations against fresh state; no separate server resolution endpoint is used. Every replacement gets a fresh
/// idempotency key and the journal hash chain is rebuilt by <see cref="OfflineWorkingStore"/>.
/// </summary>
public sealed class OfflineSyncResolver(OfflineWorkingStore store)
{
    private readonly OfflineWorkingStore _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Discards one pending entry (keep server / discard local), rebuilding the journal chain.</summary>
    public Task<IReadOnlyList<SyncJournalEntry>> KeepServerAsync(
        Guid idempotencyKey, bool cascadeDependants = true, CancellationToken cancellationToken = default) =>
        _store.DiscardEntriesAsync([idempotencyKey], cascadeDependants, cancellationToken);

    /// <summary>
    /// Keeps the local change against the server state carried by <paramref name="conflict"/>: the entry is re-based
    /// to the current server item (or re-added when the server deleted an annotation the local side edited).
    /// </summary>
    public async Task<SyncJournalEntry> KeepLocalAsync(
        Guid idempotencyKey, OfflineSyncConflict conflict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        switch (entry.Operation)
        {
            case SyncOperationKind.IndexFieldSet:
                {
                    RequireKind(entry, conflict, "indexField");
                    if (conflict.Values is null)
                    {
                        throw new OfflineSyncResolutionException("The index-field conflict carries no server field values.");
                    }

                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target,
                        WithFingerprint(entry.Base, OfflineSyncFingerprint.IndexField(conflict.Values)),
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.AnnotationAdded:
                {
                    RequireKind(entry, conflict, "annotation");
                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target,
                        WithFingerprint(entry.Base, OfflineSyncFingerprint.Absent),
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.AnnotationUpdated:
                {
                    RequireKind(entry, conflict, "annotation");
                    if (conflict.Present == true)
                    {
                        return await ReplaceRawAsync(entry, entry.Operation, entry.Target,
                            WithFingerprint(entry.Base, AnnotationFingerprint(conflict)),
                            entry.Payload!.Value, cancellationToken);
                    }

                    // The server deleted the annotation while the local side edited it: keeping the local edit means
                    // re-adding it as a new annotation.
                    return await ReplaceRawAsync(entry, SyncOperationKind.AnnotationAdded, entry.Target,
                        WithFingerprint(entry.Base, OfflineSyncFingerprint.Absent),
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.AnnotationDeleted:
                {
                    RequireKind(entry, conflict, "annotation");
                    if (conflict.Present != true)
                    {
                        throw new OfflineSyncResolutionException("The annotation conflict carries no server annotation; discard the entry instead.");
                    }

                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target,
                        WithFingerprint(entry.Base, AnnotationFingerprint(conflict)),
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.TagAdded:
            case SyncOperationKind.TagRemoved:
                {
                    RequireKind(entry, conflict, "tag");
                    var tag = conflict.Tag ?? Payload<TagPayload>(entry).Tag;
                    var normalized = OfflineSyncFingerprint.NormalizeTag(tag);
                    if (normalized.Length == 0)
                    {
                        throw new OfflineSyncResolutionException("The tag conflict carries no valid tag.");
                    }

                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target,
                        WithFingerprint(entry.Base, OfflineSyncFingerprint.Tag(conflict.Present == true, normalized)),
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.ReferenceAdded:
                {
                    RequireKind(entry, conflict, "reference");
                    var fingerprint = conflict.Present == true
                        ? OfflineSyncFingerprint.Reference(true, conflict.TargetDocumentId)
                        : OfflineSyncFingerprint.Absent;
                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target,
                        WithFingerprint(entry.Base, fingerprint), entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.ReferenceRemoved:
                {
                    RequireKind(entry, conflict, "reference");
                    if (conflict.Present != true)
                    {
                        throw new OfflineSyncResolutionException("The reference conflict carries no server reference; discard the entry instead.");
                    }

                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target,
                        WithFingerprint(entry.Base, OfflineSyncFingerprint.Reference(true, conflict.TargetDocumentId)),
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.Rename:
            case SyncOperationKind.Move:
            case SyncOperationKind.Delete:
                {
                    RequireKind(entry, conflict, "document");
                    if (conflict.Present != true || string.IsNullOrEmpty(conflict.DocumentEtag))
                    {
                        throw new OfflineSyncResolutionException(
                            "The document no longer exists on the server; discard the entry, or retarget a locally created item.");
                    }

                    var baseState = entry.Base is { } existing
                        ? existing with { DocumentEtag = conflict.DocumentEtag }
                        : new SyncJournalBase(DocumentEtag: conflict.DocumentEtag);
                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target, baseState,
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.NewVersion:
                {
                    if (conflict.Kind == "content")
                    {
                        throw new OfflineSyncResolutionException(
                            "A duplicate-content conflict is resolved with FileDuplicateAsNewAsync or a duplicate merge.");
                    }

                    RequireKind(entry, conflict, "version");
                    if (conflict.Present == true && (conflict.VersionId is null || string.IsNullOrEmpty(conflict.Sha256)))
                    {
                        throw new OfflineSyncResolutionException("The version conflict carries no complete server version.");
                    }

                    var baseState = new SyncJournalBase(
                        entry.Base?.DocumentEtag,
                        conflict.Present == true ? conflict.VersionId : null,
                        conflict.Present == true ? conflict.Sha256 : null);
                    return await ReplaceRawAsync(entry, entry.Operation, entry.Target, baseState,
                        entry.Payload!.Value, cancellationToken);
                }

            case SyncOperationKind.NewDocument:
                throw conflict.Kind == "content"
                    ? new OfflineSyncResolutionException(
                        "A duplicate-content conflict is resolved with FileDuplicateAsNewAsync or a duplicate merge.")
                    : new OfflineSyncResolutionException("A new document only conflicts on duplicate content.");

            default:
                throw new OfflineSyncResolutionException(
                    $"Operation '{entry.Operation}' has no keep-local resolution for a '{conflict.Kind}' conflict.");
        }
    }

    /// <summary>
    /// Replaces an index field's local values with a merged value set and re-bases it to the server state in the
    /// conflict (field resolution: edit a merged value).
    /// </summary>
    public async Task<SyncJournalEntry> EditMergedIndexFieldAsync(
        Guid idempotencyKey, OfflineSyncConflict conflict, IReadOnlyList<string> mergedValues,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        ArgumentNullException.ThrowIfNull(mergedValues);
        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        if (entry.Operation != SyncOperationKind.IndexFieldSet)
        {
            throw new OfflineSyncResolutionException($"Entry {idempotencyKey} is not an index-field entry.");
        }

        RequireKind(entry, conflict, "indexField");
        if (conflict.Values is null)
        {
            throw new OfflineSyncResolutionException("The index-field conflict carries no server field values.");
        }

        return await ReplaceAsync(entry, entry.Operation, entry.Target,
            WithFingerprint(entry.Base, OfflineSyncFingerprint.IndexField(conflict.Values)),
            new IndexFieldPayload(mergedValues), cancellationToken);
    }

    /// <summary>
    /// Keeps both sides of a conflict: an edited annotation whose server copy changed is added as a new annotation
    /// beside the server copy; a version conflict keeps the server version and files the local content as the next
    /// version; a duplicate-content conflict files the local item as a new/extra version anyway.
    /// </summary>
    public async Task<SyncJournalEntry> KeepBothAsync(
        Guid idempotencyKey, OfflineSyncConflict conflict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        return entry.Operation switch
        {
            SyncOperationKind.AnnotationUpdated when conflict.Kind == "annotation" =>
                await ReplaceRawAsync(entry, SyncOperationKind.AnnotationAdded, entry.Target,
                    WithFingerprint(entry.Base, OfflineSyncFingerprint.Absent),
                    entry.Payload!.Value, cancellationToken),
            SyncOperationKind.NewVersion when conflict.Kind == "version" =>
                await KeepLocalAsync(idempotencyKey, conflict, cancellationToken),
            SyncOperationKind.NewVersion or SyncOperationKind.NewDocument when conflict.Kind == "content" =>
                await FileDuplicateAsNewAsync(idempotencyKey, conflict, cancellationToken),
            SyncOperationKind.AnnotationDeleted when conflict.Kind == "annotation" =>
                throw new OfflineSyncResolutionException(
                    "A deleted annotation has no second side to keep; use keep-local or keep-server."),
            _ => throw new OfflineSyncResolutionException(
                $"Operation '{entry.Operation}' has no keep-both resolution for a '{conflict.Kind}' conflict."),
        };
    }

    /// <summary>
    /// The user's explicit "file anyway" for a duplicate-content conflict: keeps the entry and sets
    /// <see cref="NewDocumentPayload.AllowDuplicate"/> or <see cref="NewVersionPayload.AllowDuplicate"/>.
    /// </summary>
    public async Task<SyncJournalEntry> FileDuplicateAsNewAsync(
        Guid idempotencyKey, OfflineSyncConflict conflict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        if (conflict.Kind != "content")
        {
            throw new OfflineSyncResolutionException($"Entry {idempotencyKey} carries a '{conflict.Kind}' conflict, not a duplicate-content conflict.");
        }

        return entry.Operation switch
        {
            SyncOperationKind.NewDocument =>
                await ReplaceAsync(entry, entry.Operation, entry.Target, entry.Base,
                    Payload<NewDocumentPayload>(entry) with { AllowDuplicate = true }, cancellationToken),
            SyncOperationKind.NewVersion =>
                await ReplaceAsync(entry, entry.Operation, entry.Target, entry.Base,
                    Payload<NewVersionPayload>(entry) with { AllowDuplicate = true }, cancellationToken),
            _ => throw new OfflineSyncResolutionException(
                $"Operation '{entry.Operation}' cannot carry a duplicate-content override."),
        };
    }

    /// <summary>
    /// Files merged content as the next version of a version-conflicted document: stores the result as a local
    /// blob, re-bases the entry to the server's current version and replaces its payload's hash, extension and
    /// comment. Returns the replacement entry; the caller must declare the new blob in the next batch.
    /// </summary>
    public async Task<SyncJournalEntry> MergeVersionAsync(
        Guid idempotencyKey, OfflineSyncConflict conflict, byte[] mergedContent, string? fileExtension = null,
        string? comment = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        ArgumentNullException.ThrowIfNull(mergedContent);
        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        if (entry.Operation != SyncOperationKind.NewVersion)
        {
            throw new OfflineSyncResolutionException($"Entry {idempotencyKey} is not a new-version entry.");
        }

        RequireKind(entry, conflict, "version");
        if (conflict.Present != true || conflict.VersionId is null || string.IsNullOrEmpty(conflict.Sha256))
        {
            throw new OfflineSyncResolutionException("The version conflict carries no server version to merge against.");
        }

        var sha = await _store.PutLocalBlobAsync(mergedContent, cancellationToken);
        var payload = Payload<NewVersionPayload>(entry) with
        {
            Sha256 = sha,
            FileExtension = string.IsNullOrWhiteSpace(fileExtension) ? Payload<NewVersionPayload>(entry).FileExtension : fileExtension.Trim(),
            Comment = comment ?? Payload<NewVersionPayload>(entry).Comment,
        };
        return await ReplaceAsync(entry, entry.Operation, entry.Target,
            new SyncJournalBase(entry.Base?.DocumentEtag, conflict.VersionId, conflict.Sha256), payload, cancellationToken);
    }

    /// <summary>Re-targets a locally created document or folder whose parent was refused or is gone.</summary>
    public async Task<SyncJournalEntry> RetargetAsync(
        Guid idempotencyKey, Guid newParentId, CancellationToken cancellationToken = default)
    {
        if (newParentId == Guid.Empty)
        {
            throw new OfflineSyncResolutionException("Re-targeting needs a parent folder id.");
        }

        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        if (entry.Operation is not (SyncOperationKind.NewDocument or SyncOperationKind.NewFolder))
        {
            throw new OfflineSyncResolutionException(
                $"Operation '{entry.Operation}' cannot be re-targeted to another folder; only locally created documents and folders can.");
        }

        return await ReplaceRawAsync(entry, entry.Operation, entry.Target with { ParentId = newParentId },
            entry.Base, entry.Payload!.Value, cancellationToken);
    }

    /// <summary>Re-targets a locally created version to another existing document, against its supplied base state.</summary>
    public async Task<SyncJournalEntry> RetargetVersionAsync(
        Guid idempotencyKey, Guid newDocumentId, SyncJournalBase newDocumentBase,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newDocumentBase);
        if (newDocumentId == Guid.Empty)
        {
            throw new OfflineSyncResolutionException("Re-targeting a version needs a target document id.");
        }

        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        if (entry.Operation != SyncOperationKind.NewVersion)
        {
            throw new OfflineSyncResolutionException($"Entry {idempotencyKey} is not a new-version entry.");
        }

        return await ReplaceRawAsync(entry, entry.Operation, entry.Target with { DocumentId = newDocumentId },
            newDocumentBase, entry.Payload!.Value, cancellationToken);
    }

    /// <summary>
    /// Re-targets a locally created version that has no usable target document as a new document in
    /// <paramref name="newParentId"/>, carrying its content, extension, date/time and comment into the new document.
    /// </summary>
    public async Task<SyncJournalEntry> RetargetVersionAsNewDocumentAsync(
        Guid idempotencyKey, Guid newParentId, string name, Guid? maskVersionId = null,
        CancellationToken cancellationToken = default)
    {
        if (newParentId == Guid.Empty)
        {
            throw new OfflineSyncResolutionException("Re-targeting a version as a new document needs a parent folder id.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new OfflineSyncResolutionException("A re-targeted document needs a name.");
        }

        var entry = await EntryAsync(idempotencyKey, cancellationToken);
        if (entry.Operation != SyncOperationKind.NewVersion)
        {
            throw new OfflineSyncResolutionException($"Entry {idempotencyKey} is not a new-version entry.");
        }

        var payload = Payload<NewVersionPayload>(entry);
        var target = new SyncJournalTarget(
            DocumentId: Guid.CreateVersion7(),
            ParentId: newParentId,
            VersionId: entry.Target.VersionId ?? Guid.CreateVersion7());
        return await ReplaceAsync(entry, SyncOperationKind.NewDocument, target, baseExpectations: null,
            new NewDocumentPayload(name.Trim(), maskVersionId, payload.Sha256, payload.FileExtension, payload.Comment,
                payload.DocumentDate, payload.DocumentTime), cancellationToken);
    }

    private async Task<SyncJournalEntry> EntryAsync(Guid idempotencyKey, CancellationToken cancellationToken)
    {
        var entry = (await _store.ReadJournalAsync(cancellationToken))
            .SingleOrDefault(e => e.IdempotencyKey == idempotencyKey);
        return entry ?? throw new OfflineSyncResolutionException(
            $"The journal has no pending entry with idempotency key {idempotencyKey}.");
    }

    private async Task<SyncJournalEntry> ReplaceRawAsync(
        SyncJournalEntry entry, SyncOperationKind operation, SyncJournalTarget target,
        SyncJournalBase? baseExpectations, JsonElement payload, CancellationToken cancellationToken)
    {
        var replacement = new SyncJournalEditEntry(
            Guid.NewGuid(), operation, target, baseExpectations, payload, AuthoredAt: entry.AuthoredAt);
        var journal = await _store.EditJournalAsync(
            replacements: new Dictionary<Guid, SyncJournalEditEntry> { [entry.IdempotencyKey] = replacement },
            cancellationToken: cancellationToken);
        return journal.Single(e => e.IdempotencyKey == replacement.IdempotencyKey);
    }

    private async Task<SyncJournalEntry> ReplaceAsync<TPayload>(
        SyncJournalEntry entry, SyncOperationKind operation, SyncJournalTarget target,
        SyncJournalBase? baseExpectations, TPayload payload, CancellationToken cancellationToken)
        where TPayload : notnull
    {
        var replacement = SyncJournalEditEntry.Create(
            Guid.NewGuid(), operation, target, baseExpectations, payload, authoredAt: entry.AuthoredAt);
        var journal = await _store.EditJournalAsync(
            replacements: new Dictionary<Guid, SyncJournalEditEntry> { [entry.IdempotencyKey] = replacement },
            cancellationToken: cancellationToken);
        return journal.Single(e => e.IdempotencyKey == replacement.IdempotencyKey);
    }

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

    private static void RequireKind(SyncJournalEntry entry, OfflineSyncConflict conflict, string expected)
    {
        if (!string.Equals(conflict.Kind, expected, StringComparison.Ordinal))
        {
            throw new OfflineSyncResolutionException(
                $"Entry {entry.IdempotencyKey} ({entry.Operation}) carries a '{conflict.Kind}' conflict, not a '{expected}' conflict.");
        }
    }

    private static SyncJournalBase WithFingerprint(SyncJournalBase? existing, string fingerprint) =>
        new(existing?.DocumentEtag, existing?.VersionId, existing?.Sha256, fingerprint);

    private static string AnnotationFingerprint(OfflineSyncConflict conflict)
    {
        if (conflict.PageIndex is not { } page || conflict.MarkupKind is not { } kind
            || conflict.PositionX is not { } x || conflict.PositionY is not { } y)
        {
            throw new OfflineSyncResolutionException("The annotation conflict carries no complete server annotation.");
        }

        return OfflineSyncFingerprint.Annotation(page, kind, x, y, conflict.Width, conflict.Height,
            conflict.Points, conflict.Text ?? string.Empty, conflict.Color ?? string.Empty, conflict.TextStyle);
    }
}
