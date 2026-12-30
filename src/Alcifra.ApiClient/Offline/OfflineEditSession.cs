using System.Text;
using System.Text.Json;
using MimeKit;
using MimeKit.Text;
using System.Text.Json.Nodes;

namespace Alcifra.ApiClient.Offline;

/// <summary>One index field's complete value set in an offline detail save (ADR 1230).</summary>
public sealed record OfflineIndexFieldEdit(Guid FieldDefinitionId, IReadOnlyList<string> Values);

/// <summary>The outcome of one offline edit: the new pending journal and the entries the edit changed.</summary>
public sealed record OfflineEditOutcome(IReadOnlyList<SyncJournalEntry> Journal, IReadOnlyList<SyncJournalEntry> Changed);

/// <summary>
/// The shared client-side editor over a working store (ADR 1230): records the desktop/CLI/phone v1 edits as journal
/// entries against the export's base snapshot, checks the caller's base capabilities, coalesces repeated local edits
/// of one atomic item, and stores new content as local blobs. Reads never touch the server; sync preparation sends
/// the signed batch.
/// </summary>
public sealed partial class OfflineEditSession
{
    private readonly OfflineWorkingStore _store;
    private readonly OfflineSyncBaseState _baseState;
    private readonly OfflineSnapshotAuthor? _author;

    private OfflineEditSession(OfflineWorkingStore store, OfflineSyncBaseState baseState, OfflineSnapshotAuthor? author)
    {
        _store = store;
        _baseState = baseState;
        _author = author;
    }

    public OfflineWorkingStore Store => _store;

    public OfflineSyncBaseState BaseState => _baseState;

    public OfflineSnapshotAuthor? Author => _author;

    /// <summary>Opens the editor over a working store whose base snapshot was created from the opened archive.</summary>
    public static async Task<OfflineEditSession> OpenAsync(
        OfflineWorkingStore store, OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var baseState = await OfflineSyncBaseState.OpenAsync(await store.ReadableBaseAsync(cancellationToken), cancellationToken);
        return new OfflineEditSession(store, baseState, author);
    }

    /// <summary>The overlay snapshot (base + pending journal) the responder reads after this session's edits.</summary>
    public Task<OfflineWorkingSnapshot> SnapshotAsync(CancellationToken cancellationToken = default) =>
        OfflineWorkingSnapshot.OpenAsync(_store, _author, cancellationToken);

    /// <summary>The caller's capability on a document from the base snapshot, inherited from its parent for locally created items.</summary>
    public async Task<SyncCapability?> CapabilityAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var journal = await _store.ReadJournalAsync(cancellationToken);
        return await CapabilityAsync(documentId, journal, cancellationToken);
    }

    public Task<OfflineEditOutcome> CreateFolderAsync(
        Guid parentId, string name, Guid? maskVersionId = null, Guid? proposedId = null,
        CancellationToken cancellationToken = default) =>
        CreateFolderAsync(parentId, name, maskVersionId, fields: null, proposedId, cancellationToken);

    /// <summary>Creates a folder, with the mask's required field values for a typed folder (mobile #532).</summary>
    public async Task<OfflineEditOutcome> CreateFolderAsync(
        Guid parentId, string name, Guid? maskVersionId, IReadOnlyList<OfflineFieldValue>? fields,
        Guid? proposedId = null, CancellationToken cancellationToken = default)
    {
        RequireName(name);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(parentId, journal, cancellationToken);
        Require(capability, c => c.CanCreateSubItems, "create folders in");
        var id = proposedId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.NewFolder,
            new SyncJournalTarget(DocumentId: id, ParentId: parentId), null,
            new NewFolderPayload(name.Trim(), maskVersionId, fields is { Count: > 0 } ? fields : null),
            authoredAt: DateTimeOffset.UtcNow);
        var updated = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(updated, edit);
    }

    /// <summary>
    /// Creates a contact or an appointment offline through its dedicated form (mobile #532): the card travels as the
    /// structured payload and the server creates the entry through the same vCard/iCalendar composer as online.
    /// </summary>
    public async Task<OfflineEditOutcome> CreateTypedCardAsync(
        Guid parentId, string prompt, string name, string cardJson, Guid? maskVersionId = null,
        IReadOnlyList<OfflineFieldValue>? fields = null, Guid? proposedId = null, CancellationToken cancellationToken = default)
    {
        if (prompt is not ("contact" or "appointment"))
        {
            throw new OfflineEditException($"'{prompt}' is not a typed card kind.");
        }

        RequireName(name);
        if (string.IsNullOrWhiteSpace(cardJson))
        {
            throw new OfflineEditException("A typed card needs its structured content.");
        }

        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(parentId, journal, cancellationToken);
        Require(capability, c => c.CanCreateSubItems, "create entries in");
        var id = proposedId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.NewDocument,
            new SyncJournalTarget(DocumentId: id, ParentId: parentId), null,
            new NewDocumentPayload(name.Trim(), maskVersionId, Fields: fields is { Count: > 0 } ? fields : null,
                TypedCardKind: prompt, TypedCardJson: cardJson),
            authoredAt: DateTimeOffset.UtcNow);
        var updated = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(updated, edit);
    }

    public async Task<OfflineEditOutcome> CreateDocumentAsync(
        Guid parentId, string name, byte[]? content = null, string? fileExtension = null, Guid? maskVersionId = null,
        string? comment = null, DateOnly? documentDate = null, TimeOnly? documentTime = null,
        Guid? proposedId = null, Guid? proposedVersionId = null, CancellationToken cancellationToken = default)
    {
        RequireName(name);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(parentId, journal, cancellationToken);
        Require(capability, c => c.CanCreateSubItems, "file documents in");
        var documentId = proposedId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        string? sha = null;
        Guid? versionId = null;
        if (content is { Length: > 0 })
        {
            sha = await _store.PutLocalBlobAsync(content, cancellationToken);
            versionId = proposedVersionId is { } givenVersion && givenVersion != Guid.Empty ? givenVersion : Guid.CreateVersion7();
        }

        var extension = string.IsNullOrWhiteSpace(fileExtension) ? Path.GetExtension(name) : fileExtension.Trim();
        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.NewDocument,
            new SyncJournalTarget(DocumentId: documentId, ParentId: parentId, VersionId: versionId), null,
            new NewDocumentPayload(name.Trim(), maskVersionId, sha, sha is null ? null : extension, comment, documentDate, documentTime),
            authoredAt: DateTimeOffset.UtcNow);
        var updated = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(updated, edit);
    }

    /// <summary>
    /// Creates a note in a notebook or section offline (mobile #532): the RFC-822 note a notes client reads, with
    /// its correlation UUID, journaled as a new document the server files under the Note mask with its required fields.
    /// </summary>
    public async Task<OfflineEditOutcome> CreateNoteAsync(
        Guid parentId, string title, string body, Guid? proposedId = null, Guid? proposedVersionId = null,
        DateTimeOffset? authoredAt = null, CancellationToken cancellationToken = default)
    {
        RequireName(title);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(parentId, journal, cancellationToken);
        Require(capability, c => c.CanCreateSubItems, "create notes in");
        var snapshot = await SnapshotAsync(cancellationToken);
        var siblings = (await ReadRowsAsync(snapshot, "tree/documents.jsonl", cancellationToken))
            .Where(r => GuidOf(r, "parentId") == parentId).Select(r => Str(r, "name") ?? string.Empty).ToList();
        var trimmed = title.Trim();
        var name = trimmed;
        for (var i = 2; siblings.Contains(name, StringComparer.OrdinalIgnoreCase); i++)
        {
            name = $"{trimmed} ({i})";
        }

        var now = authoredAt ?? DateTimeOffset.UtcNow;
        var uuid = Guid.NewGuid().ToString();
        var bytes = ComposeNote(name, body, uuid, now);
        var documentId = proposedId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        var versionId = proposedVersionId is { } givenVersion && givenVersion != Guid.Empty ? givenVersion : Guid.CreateVersion7();
        var sha = await _store.PutLocalBlobAsync(bytes, cancellationToken);
        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.NewDocument,
            new SyncJournalTarget(DocumentId: documentId, ParentId: parentId, VersionId: versionId), null,
            new NewDocumentPayload(name, null, sha, ".eml",
                DocumentDate: DateOnly.FromDateTime(now.UtcDateTime), DocumentTime: TimeOnly.FromDateTime(now.UtcDateTime),
                Note: true, NoteUuid: uuid),
            authoredAt: now);
        var updated = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(updated, edit);
    }

    private static byte[] ComposeNote(string title, string body, string uuid, DateTimeOffset when)
    {
        var message = new MimeMessage
        {
            Subject = title,
            Date = when,
            Body = new TextPart(TextFormat.Plain) { Text = body ?? string.Empty },
        };
        message.Headers.Add("X-Universally-Unique-Identifier", uuid);
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    public async Task<OfflineEditOutcome> CreateVersionAsync(
        Guid documentId, byte[] content, string fileExtension, string? comment = null, DateOnly? documentDate = null,
        TimeOnly? documentTime = null, Guid? proposedVersionId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length == 0)
        {
            throw new OfflineEditException("A new version needs content.");
        }

        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanEditContent, "add a version to");
        var sha = await _store.PutLocalBlobAsync(content, cancellationToken);
        var versionId = proposedVersionId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7();
        var dependencies = new List<Guid>();
        var (baseState, prior) = VersionBase(journal, documentId);
        if (prior is { } previousVersion)
        {
            dependencies.Add(previousVersion.IdempotencyKey);
        }

        var creation = LocallyCreated(journal, documentId);
        if (creation is { } created && prior is null)
        {
            dependencies.Add(created.IdempotencyKey);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.NewVersion,
            new SyncJournalTarget(DocumentId: documentId, VersionId: versionId), baseState,
            new NewVersionPayload(sha, NormalizeExtension(fileExtension, documentId), documentDate, documentTime, comment),
            dependencies.Distinct().ToList(), DateTimeOffset.UtcNow);
        var updated = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(updated, edit);
    }

    public async Task<OfflineEditOutcome> RenameAsync(Guid documentId, string newName, CancellationToken cancellationToken = default)
    {
        RequireName(newName);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var creation = LocallyCreated(journal, documentId);
        if (creation is { } created)
        {
            var payload = ChangeCreationName(created, newName.Trim());
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [created.IdempotencyKey] = payload },
                cancellationToken: cancellationToken);
            return Outcome(updated, payload);
        }

        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanEditIndexData, "rename");
        var baseState = RequireEtag(documentId);
        var existing = journal.LastOrDefault(e => e.Operation == SyncOperationKind.Rename && e.Target.DocumentId == documentId);
        if (existing is not null)
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.Rename, existing.Target,
                existing.Base, new RenamePayload(newName.Trim()), authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [existing.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: documentId), baseState, new RenamePayload(newName.Trim()),
            authoredAt: DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> MoveAsync(Guid documentId, Guid newParentId, CancellationToken cancellationToken = default)
    {
        if (newParentId == Guid.Empty)
        {
            throw new OfflineEditException("Move needs a target folder.");
        }

        var journal = await _store.ReadJournalAsync(cancellationToken);
        var creation = LocallyCreated(journal, documentId);
        if (creation is { } created)
        {
            var payload = ChangeCreationParent(created, newParentId);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [created.IdempotencyKey] = payload },
                cancellationToken: cancellationToken);
            return Outcome(updated, payload);
        }

        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanMove, "move");
        var baseState = RequireEtag(documentId);
        var existing = journal.LastOrDefault(e => e.Operation == SyncOperationKind.Move && e.Target.DocumentId == documentId);
        if (existing is not null)
        {
            var replacement = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.Move, existing.Target,
                existing.Base, new MovePayload(newParentId), authoredAt: DateTimeOffset.UtcNow);
            var updated = await _store.EditJournalAsync(
                replacements: new Dictionary<Guid, SyncJournalEditEntry> { [existing.IdempotencyKey] = replacement },
                cancellationToken: cancellationToken);
            return Outcome(updated, replacement);
        }

        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.Move,
            new SyncJournalTarget(DocumentId: documentId), baseState, new MovePayload(newParentId),
            authoredAt: DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> DeleteAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var snapshot = await SnapshotAsync(cancellationToken);
        var subtree = await SubtreeIdsAsync(snapshot, documentId, cancellationToken);
        if (LocallyCreated(journal, documentId) is not null)
        {
            var dependantKeys = journal.Where(e => TargetsAny(e, subtree) || DependsOn(e, journal, subtree)).Select(e => e.IdempotencyKey).ToList();
            var updated = await _store.EditJournalAsync(removeIdempotencyKeys: dependantKeys, cancellationToken: cancellationToken);
            return new OfflineEditOutcome(updated, []);
        }

        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanDelete, "delete");
        var baseState = RequireEtag(documentId);
        var pendingForSubtree = journal.Where(e => TargetsAny(e, subtree)).Select(e => e.IdempotencyKey).ToList();
        var edit = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.Delete,
            new SyncJournalTarget(DocumentId: documentId), baseState, new SyncEmptyPayload(),
            authoredAt: DateTimeOffset.UtcNow);
        var journalAfter = await _store.EditJournalAsync(
            removeIdempotencyKeys: pendingForSubtree.Count > 0 ? pendingForSubtree : null,
            additions: [edit], cancellationToken: cancellationToken);
        return Outcome(journalAfter, edit);
    }

    public async Task<OfflineEditOutcome> SetIndexFieldAsync(
        Guid documentId, Guid fieldDefinitionId, IReadOnlyList<string> values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var capability = await CapabilityAsync(documentId, journal, cancellationToken);
        Require(capability, c => c.CanEditIndexData, "edit index data on");
        var baseFingerprint = await _baseState.IndexFieldFingerprintAsync(documentId, fieldDefinitionId, cancellationToken);
        var desiredFingerprint = OfflineSyncFingerprint.IndexField(values);
        var existing = journal.LastOrDefault(e => e.Operation == SyncOperationKind.IndexFieldSet
            && e.Target.DocumentId == documentId && e.Target.FieldDefinitionId == fieldDefinitionId);
        if (existing is null && desiredFingerprint == baseFingerprint)
        {
            return new OfflineEditOutcome(journal, []);
        }

        if (existing is not null && desiredFingerprint == OfflineSyncFingerprint.IndexField(
                SyncJournal.PayloadOf<IndexFieldPayload>(existing).Values)
            && existing.Base?.ItemFingerprint == baseFingerprint)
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

    public async Task<OfflineEditOutcome> SetTagsAsync(
        Guid documentId, IReadOnlyList<string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var snapshot = await SnapshotAsync(cancellationToken);
        var current = await TagsOfAsync(snapshot, documentId, cancellationToken);
        var desired = tags.Select(OfflineSyncFingerprint.NormalizeTag).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        var baseTags = await BaseTagsAsync(documentId, cancellationToken);
        var removals = new HashSet<Guid>();
        var replacements = new Dictionary<Guid, SyncJournalEditEntry>();
        var additions = new List<SyncJournalEditEntry>();
        var changedKeys = new List<Guid>();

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

            var add = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.TagAdded,
                new SyncJournalTarget(DocumentId: documentId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(baseTags.Contains(tag), tag)),
                new TagPayload(tag), DependenciesFor(journal, documentId), DateTimeOffset.UtcNow);
            additions.Add(add);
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

            var remove = SyncJournalEditEntry.Create(Guid.NewGuid(), SyncOperationKind.TagRemoved,
                new SyncJournalTarget(DocumentId: documentId),
                new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(baseTags.Contains(tag), tag)),
                new TagPayload(tag), DependenciesFor(journal, documentId), DateTimeOffset.UtcNow);
            additions.Add(remove);
        }

        _ = replacements;
        var updated = await _store.EditJournalAsync(
            removeIdempotencyKeys: removals.Count > 0 ? removals : null,
            additions: additions.Count > 0 ? additions : null,
            cancellationToken: cancellationToken);
        return Outcome(updated, [.. additions.Select(a => a.IdempotencyKey)]);
    }

    public async Task<OfflineEditOutcome> SaveDetailAsync(
        Guid documentId, string name, IReadOnlyList<OfflineIndexFieldEdit> fields, IReadOnlyList<string> tags,
        CancellationToken cancellationToken = default)
    {
        RequireName(name);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(tags);
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var snapshot = await SnapshotAsync(cancellationToken);
        var currentName = await NameOfAsync(snapshot, documentId, cancellationToken);
        var rename = name.Trim() == currentName ? null : name.Trim();
        var fieldChanges = new List<(Guid FieldId, IReadOnlyList<string> Values)>();
        foreach (var field in fields)
        {
            var current = await FieldValuesAsync(snapshot, documentId, field.FieldDefinitionId, cancellationToken);
            if (!current.SequenceEqual(field.Values, StringComparer.Ordinal))
            {
                fieldChanges.Add((field.FieldDefinitionId, field.Values));
            }
        }

        var currentTags = await TagsOfAsync(snapshot, documentId, cancellationToken);
        var desiredTags = tags.Select(OfflineSyncFingerprint.NormalizeTag).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        var tagChanged = !currentTags.SetEquals(desiredTags);
        if (rename is null && fieldChanges.Count == 0 && !tagChanged)
        {
            return new OfflineEditOutcome(journal, []);
        }

        var changed = new List<Guid>();
        if (rename is { } newName)
        {
            var outcome = await RenameInternalAsync(documentId, newName, journal, cancellationToken);
            journal = outcome.Journal;
            changed.AddRange(outcome.Changed.Select(e => e.IdempotencyKey));
        }

        foreach (var (fieldId, values) in fieldChanges)
        {
            var outcome = await SetIndexFieldInternalAsync(documentId, fieldId, values, journal, cancellationToken);
            journal = outcome.Journal;
            changed.AddRange(outcome.Changed.Select(e => e.IdempotencyKey));
        }

        if (tagChanged)
        {
            var outcome = await SetTagsInternalAsync(documentId, desiredTags, journal, snapshot, cancellationToken);
            journal = outcome.Journal;
            changed.AddRange(outcome.Changed.Select(e => e.IdempotencyKey));
        }

        return Outcome(journal, [.. changed]);
    }

}

/// <summary>A refused offline edit: the base snapshot does not allow it or lacks what the operation needs.</summary>
public sealed class OfflineEditException(string message) : Exception(message);
