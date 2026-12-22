using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alcifra.ApiClient.Offline;

/// <summary>The outcome of one sync attempt, ready for the change-list dialog.</summary>
public sealed record OfflineSyncRunResult(
    OfflineSyncBatchState Batch,
    OfflineSyncState State,
    IReadOnlyList<OfflineChangeRow> Rows,
    int Applied,
    int Conflicted,
    int Refused,
    int Waiting,
    int Pending);

/// <summary>
/// The shared client-side sync coordinator (ADR 1230 client UI): turns selected pending journal entries into one
/// signed batch, resumes the same signature after a network failure, uploads local blobs, applies through the server
/// spine, advances the base snapshot for applied entries, prunes unreferenced blobs, keeps conflict/refusal state, and
/// exposes the resolution flows. All clients call this; the host supplies the signing key and user-presence prompt.
/// </summary>
public sealed class OfflineSyncSession
{
    private readonly OfflineWorkingStore _store;
    private readonly OfflineSnapshotAuthor? _author;
    private OfflineSignedBatch? _signedBatch;
    private HashSet<Guid> _signedSelection = [];

    private OfflineSyncSession(OfflineWorkingStore store, OfflineSnapshotAuthor? author)
    {
        _store = store;
        _author = author;
    }

    public OfflineWorkingStore Store => _store;

    public static OfflineSyncSession Open(OfflineWorkingStore store, OfflineSnapshotAuthor? author = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new OfflineSyncSession(store, author);
    }

    public async Task<OfflineChangeList> ListChangesAsync(CancellationToken cancellationToken = default)
    {
        var state = await OfflineSyncState.LoadAsync(_store, cancellationToken);
        return await OfflineChangeList.BuildAsync(_store, state, cancellationToken);
    }

    /// <summary>
    /// Synchronises the selected pending entries (plus their dependency closure) as one signed batch: signs once with
    /// <paramref name="key"/> (asking for user presence), preparations seal sealed-mask content to the server's current
    /// audience when <paramref name="onlineCore"/> is supplied, uploads local blobs, applies, advances the base for
    /// applied entries and keeps conflicts/refusals for resolution.
    /// </summary>
    public async Task<OfflineSyncRunResult> SyncAsync(
        IOfflineSigningKey key,
        IReadOnlyCollection<Guid> selectedKeys,
        ApiCore? onlineCore = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(selectedKeys);
        var core = onlineCore ?? throw new OfflineSyncClientException("Syncing needs an online session.");
        if (selectedKeys.Count == 0)
        {
            throw new OfflineSyncClientException("Select at least one pending change to sync.");
        }

        var journal = await _store.ReadJournalAsync(cancellationToken);
        var selected = Closure(journal, selectedKeys);
        if (selected.Count == 0)
        {
            throw new OfflineSyncClientException("None of the selected changes is still pending in the journal.");
        }

        (journal, selected) = await PrepareSealedContentAsync(journal, selected, core, cancellationToken);

        var declarations = await BlobDeclarationsAsync(selected, cancellationToken);
        var currentKeys = selected.Select(e => e.IdempotencyKey).ToHashSet();
        var canReuse = _signedBatch is not null && _signedBatch.Header.JournalId == _store.JournalId
            && _signedBatch.Entries.Select(e => e.IdempotencyKey).ToHashSet().SetEquals(currentKeys);
        var batch = canReuse
            ? _signedBatch!
            : await new OfflineBatchSigner(key).SignAsync(_store.JournalId, selected, cancellationToken: cancellationToken);
        _signedBatch = batch;
        _signedSelection = currentKeys;

        var client = new OfflineSyncClient(core);
        var (state, _) = await client.CreateOrResumeAsync(batch, declarations, cancellationToken);
        var uploaded = await client.UploadMissingBlobsAsync(state, async (blob, token) =>
            await _store.ReadLocalBlobAsync(blob.Sha256, token) is { } bytes ? new MemoryStream(bytes) : null, cancellationToken);
        var appliedState = await client.ApplyAsync(uploaded, cancellationToken);
        _signedBatch = null;
        return await CompleteAsync(appliedState, journal, cancellationToken);
    }

    private async Task<OfflineSyncRunResult> CompleteAsync(
        OfflineSyncBatchState appliedState, IReadOnlyList<SyncJournalEntry> journal, CancellationToken cancellationToken)
    {
        var byKey = journal.ToDictionary(e => e.IdempotencyKey);
        var resultByKey = appliedState.Entries.ToDictionary(e => e.IdempotencyKey);
        var state = await OfflineSyncState.LoadAsync(_store, cancellationToken);
        var appliedPairs = new List<(SyncJournalEntry Entry, OfflineSyncEntryState Result)>();
        var now = DateTimeOffset.UtcNow;
        foreach (var result in appliedState.Entries)
        {
            if (!byKey.TryGetValue(result.IdempotencyKey, out var entry))
            {
                continue;
            }

            if (result.Status == "applied")
            {
                state.Entries.Remove(result.IdempotencyKey);
                appliedPairs.Add((entry, result));
            }
            else if (result.Status is "conflicted" or "refused" or "waiting")
            {
                state.Entries[result.IdempotencyKey] = new OfflineEntryResult(
                    result.Status, result.ErrorCode, null, result.Conflict, now);
            }
        }

        await OfflineBaseAdvancer.AdvanceAsync(_store, appliedPairs, _author, cancellationToken);
        if (appliedPairs.Count > 0)
        {
            await _store.ClearServerCurrentAsync(cancellationToken);
        }

        var appliedKeys = appliedPairs.Select(p => p.Entry.IdempotencyKey).ToHashSet();
        var remaining = await _store.CompactJournalAsync(appliedKeys, cancellationToken);
        state.Entries.Keys.Where(k => remaining.All(e => e.IdempotencyKey != k) && !resultByKey.ContainsKey(k)).ToList()
            .ForEach(k => state.Entries.Remove(k));
        var keepBlobs = BlobShas(remaining);
        await _store.PruneLocalBlobsAsync(keepBlobs, cancellationToken);
        state.LastReport = new OfflineSyncReport(appliedState.BatchId, now,
            appliedState.AppliedCount, appliedState.ConflictedCount, appliedState.RefusedCount, appliedState.WaitingCount);
        await state.SaveAsync(_store, cancellationToken);
        var rows = await OfflineChangeList.BuildAsync(_store, state, cancellationToken);
        var pendingCount = rows.Rows.Count(r => r.State is "pending" or "waiting");
        return new OfflineSyncRunResult(appliedState, state, rows.Rows, appliedState.AppliedCount,
            appliedState.ConflictedCount, appliedState.RefusedCount, appliedState.WaitingCount, pendingCount);
    }

    // ---- resolution flows (ADR 1230 slice 5; shared by desktop/CLI/phone dialogs) -------------------------

    public Task<OfflineChangeList> DiscardAsync(Guid idempotencyKey, bool cascadeDependants = true, CancellationToken cancellationToken = default) =>
        ResolveAsync(async resolver =>
        {
            await resolver.KeepServerAsync(idempotencyKey, cascadeDependants, cancellationToken);
            return idempotencyKey;
        }, cancellationToken);

    public Task<OfflineChangeList> KeepServerAsync(Guid idempotencyKey, CancellationToken cancellationToken = default) =>
        DiscardAsync(idempotencyKey, true, cancellationToken);

    public Task<OfflineChangeList> KeepLocalAsync(Guid idempotencyKey, OfflineSyncConflict conflict, CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.KeepLocalAsync(idempotencyKey, conflict, cancellationToken), cancellationToken);

    public Task<OfflineChangeList> KeepBothAsync(Guid idempotencyKey, OfflineSyncConflict conflict, CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.KeepBothAsync(idempotencyKey, conflict, cancellationToken), cancellationToken);

    public Task<OfflineChangeList> EditMergedIndexFieldAsync(Guid idempotencyKey, OfflineSyncConflict conflict,
        IReadOnlyList<string> mergedValues, CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.EditMergedIndexFieldAsync(idempotencyKey, conflict, mergedValues, cancellationToken), cancellationToken);

    public Task<OfflineChangeList> FileDuplicateAsNewAsync(Guid idempotencyKey, OfflineSyncConflict conflict, CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.FileDuplicateAsNewAsync(idempotencyKey, conflict, cancellationToken), cancellationToken);

    public Task<OfflineChangeList> MergeVersionAsync(Guid idempotencyKey, OfflineSyncConflict conflict, byte[] mergedContent,
        string? fileExtension = null, string? comment = null, CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.MergeVersionAsync(idempotencyKey, conflict, mergedContent, fileExtension, comment, cancellationToken), cancellationToken);

    public Task<OfflineChangeList> RetargetAsync(Guid idempotencyKey, Guid newParentId, CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.RetargetAsync(idempotencyKey, newParentId, cancellationToken), cancellationToken);

    public Task<OfflineChangeList> RetargetVersionAsync(Guid idempotencyKey, Guid newDocumentId, SyncJournalBase newBase,
        CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.RetargetVersionAsync(idempotencyKey, newDocumentId, newBase, cancellationToken), cancellationToken);

    public Task<OfflineChangeList> RetargetVersionAsNewDocumentAsync(Guid idempotencyKey, Guid newParentId, string name,
        Guid? maskVersionId = null, CancellationToken cancellationToken = default) =>
        ResolveAsync(resolver => resolver.RetargetVersionAsNewDocumentAsync(idempotencyKey, newParentId, name, maskVersionId, cancellationToken), cancellationToken);

    public async Task<OfflineChangeList> MergeDuplicateAsync(
        OfflineSyncBaseState baseState, Guid conflictedKey, OfflineSyncConflict conflict,
        OfflineDuplicateCandidateState candidate, IReadOnlyCollection<Guid> selectedKeys,
        CancellationToken cancellationToken = default)
    {
        var plan = await OfflineDuplicateMerge.ApplyAsync(_store, baseState, conflictedKey, conflict, candidate, selectedKeys, cancellationToken);
        await PruneStateAsync(cancellationToken);
        _ = plan;
        return await ListChangesAsync(cancellationToken);
    }

    public async Task<OfflineChangeList> MergeWithToolAsync(
        Guid idempotencyKey, OfflineSyncConflict conflict, OfflineMergeToolCommand command,
        byte[] baseContent, byte[] localContent, byte[] serverContent, string? fileExtension = null,
        string? comment = null, CancellationToken cancellationToken = default)
    {
        var run = await OfflineMergeTool.RunAsync(command, baseContent, localContent, serverContent, fileExtension, cancellationToken);
        if (!run.Succeeded || run.Content is null)
        {
            throw new OfflineMergeToolException(run.Error ?? (run.Cancelled ? "The merge was cancelled." : "The merge tool failed."));
        }

        return await MergeVersionAsync(idempotencyKey, conflict, run.Content, fileExtension, comment, cancellationToken);
    }

    // ---- preparation --------------------------------------------------------------------------------------

    private async Task<(IReadOnlyList<SyncJournalEntry> Journal, List<SyncJournalEntry> Selected)> PrepareSealedContentAsync(
        IReadOnlyList<SyncJournalEntry> journal, List<SyncJournalEntry> selected, ApiCore onlineCore,
        CancellationToken cancellationToken)
    {
        var masks = await MaskIdsAsync(cancellationToken);
        var documents = await ReadRowsAsync("tree/documents.jsonl", cancellationToken);
        var versions = await ReadRowsAsync("tree/versions.jsonl", cancellationToken);
        var audiences = new OfflineSealAudienceClient(onlineCore);
        var replacements = new Dictionary<Guid, SyncJournalEditEntry>();
        var changedSelection = new Dictionary<Guid, Guid>();
        foreach (var entry in selected)
        {
            var (sha, extension) = entry.Operation switch
            {
                SyncOperationKind.NewDocument => (SyncJournal.PayloadOf<NewDocumentPayload>(entry).Sha256, SyncJournal.PayloadOf<NewDocumentPayload>(entry).FileExtension),
                SyncOperationKind.NewVersion => (SyncJournal.PayloadOf<NewVersionPayload>(entry).Sha256, SyncJournal.PayloadOf<NewVersionPayload>(entry).FileExtension),
                _ => (null, null),
            };
            if (string.IsNullOrWhiteSpace(sha) || IsEnvelopeExtension(extension)
                || await _store.ReadLocalBlobAsync(sha, cancellationToken) is not { } plaintext)
            {
                continue;
            }

            var needsSeal = NeedsSealing(entry, masks, documents, versions);
            if (!needsSeal)
            {
                continue;
            }

            OfflineSealAudienceInfo? audience;
            if (entry.Operation == SyncOperationKind.NewVersion && entry.Target.DocumentId is { } documentId)
            {
                audience = await audiences.GetForDocumentAsync(documentId, cancellationToken);
            }
            else if (entry.Operation == SyncOperationKind.NewDocument && entry.Target.ParentId is { } parentId
                && entry.Target.DocumentId is { } proposedId && MaskIdOf(entry, masks) is { } maskId)
            {
                audience = await audiences.GetForNewDocumentAsync(parentId, maskId, cancellationToken);
                _ = proposedId;
            }
            else
            {
                continue;
            }

            var contentType = ContentTypeFor(extension);
            var envelope = audience.Seal(plaintext, contentType);
            var envelopeSha = await _store.PutLocalBlobAsync(envelope, cancellationToken);
            var newKey = Guid.NewGuid();
            changedSelection[entry.IdempotencyKey] = newKey;
            replacements[entry.IdempotencyKey] = entry.Operation switch
            {
                SyncOperationKind.NewDocument => SyncJournalEditEntry.Create(newKey, entry.Operation, entry.Target, entry.Base,
                    SyncJournal.PayloadOf<NewDocumentPayload>(entry) with { Sha256 = envelopeSha, FileExtension = SealedDocument.FileExtension },
                    authoredAt: entry.AuthoredAt),
                _ => SyncJournalEditEntry.Create(newKey, entry.Operation, entry.Target, entry.Base,
                    SyncJournal.PayloadOf<NewVersionPayload>(entry) with { Sha256 = envelopeSha, FileExtension = SealedDocument.FileExtension },
                    authoredAt: entry.AuthoredAt),
            };
        }

        if (replacements.Count == 0)
        {
            return (journal, selected);
        }

        await _store.EditJournalAsync(replacements: replacements, cancellationToken: cancellationToken);
        await PruneStateAsync(cancellationToken);
        var updated = await _store.ReadJournalAsync(cancellationToken);
        var wanted = selected.Select(e => changedSelection.GetValueOrDefault(e.IdempotencyKey, e.IdempotencyKey)).ToHashSet();
        return (updated, [.. updated.Where(e => wanted.Contains(e.IdempotencyKey)).OrderBy(e => e.Sequence)]);
    }

    private bool NeedsSealing(SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> masks,
        List<JsonObject> documents, List<JsonObject> versions)
    {
        if (entry.Operation == SyncOperationKind.NewDocument)
        {
            return MaskIdOf(entry, masks) == SealedDocument.MaskId;
        }

        if (entry.Operation != SyncOperationKind.NewVersion || entry.Target.DocumentId is not { } documentId)
        {
            return false;
        }

        var document = documents.FirstOrDefault(d => GuidOf(d, "id") == documentId);
        if (document is not null && GuidOf(document, "maskVersionId") is { } maskVersion && maskVersion != Guid.Empty
            && masks.TryGetValue(maskVersion, out var maskId) && maskId == SealedDocument.MaskId)
        {
            return true;
        }

        return versions.Any(v => GuidOf(v, "documentId") == documentId
            && (IsEnvelopeExtension(Str(v, "fileExtension"))
                || string.Equals(Str(v, "contentType"), "application/pkcs7-mime", StringComparison.OrdinalIgnoreCase)));
    }

    private static Guid? MaskIdOf(SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> masks)
    {
        if (entry.Operation != SyncOperationKind.NewDocument)
        {
            return null;
        }

        var maskVersion = SyncJournal.PayloadOf<NewDocumentPayload>(entry).MaskVersionId;
        return maskVersion is { } id && masks.TryGetValue(id, out var maskId) ? maskId : null;
    }

    private async Task<IReadOnlyDictionary<Guid, Guid>> MaskIdsAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<Guid, Guid>();
        if (await _store.ReadBaseFileAsync("masks/masks.json", cancellationToken) is not { Length: > 0 } bytes)
        {
            return map;
        }

        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return map;
        }

        foreach (var mask in document.RootElement.EnumerateArray())
        {
            if (mask.TryGetProperty("maskId", out var maskIdElement) && maskIdElement.TryGetGuid(out var maskId)
                && mask.TryGetProperty("version", out var version) && version.TryGetProperty("maskVersionId", out var versionElement)
                && versionElement.TryGetGuid(out var versionId))
            {
                map[versionId] = maskId;
            }
        }

        return map;
    }

    private static bool IsEnvelopeExtension(string? extension) =>
        string.Equals(extension, ".p7m", StringComparison.OrdinalIgnoreCase);

    private static string ContentTypeFor(string? extension) => extension?.ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".txt" => "text/plain",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => "application/octet-stream",
    };

    private async Task<List<OfflineSyncBlobDeclaration>> BlobDeclarationsAsync(
        IReadOnlyList<SyncJournalEntry> selected, CancellationToken cancellationToken)
    {
        var declarations = new Dictionary<string, OfflineSyncBlobDeclaration>(StringComparer.Ordinal);
        foreach (var entry in selected)
        {
            var (sha, extension) = entry.Operation switch
            {
                SyncOperationKind.NewDocument => (SyncJournal.PayloadOf<NewDocumentPayload>(entry).Sha256, SyncJournal.PayloadOf<NewDocumentPayload>(entry).FileExtension),
                SyncOperationKind.NewVersion => (SyncJournal.PayloadOf<NewVersionPayload>(entry).Sha256, SyncJournal.PayloadOf<NewVersionPayload>(entry).FileExtension),
                _ => (null, null),
            };
            if (string.IsNullOrWhiteSpace(sha) || declarations.ContainsKey(sha))
            {
                continue;
            }

            var bytes = await _store.ReadLocalBlobAsync(sha, cancellationToken)
                ?? throw new OfflineSyncClientException($"The local content '{sha}' is missing from the working store.");
            var type = IsEnvelopeExtension(extension) ? "application/pkcs7-mime" : extension?.ToLowerInvariant() switch
            {
                ".pdf" => "application/pdf",
                ".txt" => "text/plain",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                _ => "application/octet-stream",
            };
            declarations[sha] = new OfflineSyncBlobDeclaration(sha, bytes.Length, type);
        }

        return [.. declarations.Values];
    }

    private static List<SyncJournalEntry> Closure(IReadOnlyList<SyncJournalEntry> journal, IReadOnlyCollection<Guid> selectedKeys)
    {
        var bySequence = journal.ToDictionary(e => e.Sequence);
        var chosen = journal.Where(e => selectedKeys.Contains(e.IdempotencyKey)).Select(e => e.Sequence).ToHashSet();
        var queue = new Queue<long>(chosen);
        while (queue.Count > 0)
        {
            var sequence = queue.Dequeue();
            foreach (var dependency in bySequence[sequence].Dependencies)
            {
                if (chosen.Add(dependency) && bySequence.ContainsKey(dependency))
                {
                    queue.Enqueue(dependency);
                }
            }
        }

        return [.. chosen.Where(bySequence.ContainsKey).Order().Select(s => bySequence[s])];
    }

    private static HashSet<string> BlobShas(IReadOnlyList<SyncJournalEntry> journal)
    {
        var shas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in journal)
        {
            var sha = entry.Operation switch
            {
                SyncOperationKind.NewDocument => SyncJournal.PayloadOf<NewDocumentPayload>(entry).Sha256,
                SyncOperationKind.NewVersion => SyncJournal.PayloadOf<NewVersionPayload>(entry).Sha256,
                _ => null,
            };
            if (sha is { Length: > 0 })
            {
                shas.Add(sha);
            }
        }

        return shas;
    }

    private async Task<OfflineChangeList> ResolveAsync<T>(Func<OfflineSyncResolver, Task<T>> resolve, CancellationToken cancellationToken)
    {
        _ = await resolve(new OfflineSyncResolver(_store));
        await PruneStateAsync(cancellationToken);
        return await ListChangesAsync(cancellationToken);
    }

    private async Task PruneStateAsync(CancellationToken cancellationToken)
    {
        var journal = await _store.ReadJournalAsync(cancellationToken);
        var keys = journal.Select(e => e.IdempotencyKey).ToHashSet();
        var state = await OfflineSyncState.LoadAsync(_store, cancellationToken);
        var removed = state.Entries.Keys.Where(k => !keys.Contains(k)).ToList();
        if (removed.Count > 0)
        {
            foreach (var key in removed)
            {
                state.Entries.Remove(key);
            }

            await state.SaveAsync(_store, cancellationToken);
        }
    }

    private async Task<List<JsonObject>> ReadRowsAsync(string path, CancellationToken cancellationToken)
    {
        var rows = new List<JsonObject>();
        if (await _store.ReadBaseFileAsync(path, cancellationToken) is not { Length: > 0 } bytes)
        {
            return rows;
        }

        var text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (JsonNode.Parse(line) is JsonObject row)
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private static Guid GuidOf(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : Guid.Empty;

    private static string? Str(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) ? text : null;
}
