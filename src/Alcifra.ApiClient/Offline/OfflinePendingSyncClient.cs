using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The shared server-staged pending-sync client (ADR 1230 slice 6): the phone stages a self-contained fragment of
/// unresolved journal entries plus dependencies and blobs through the root rel, uploads blobs to their presigned
/// addresses and confirms them; the desktop lists the user's pending batches, reads one, downloads its blobs,
/// resolves and applies under its own signature, and discards the pending batch afterwards. It never composes a path
/// (ADR 0543).
/// </summary>
public sealed class OfflinePendingSyncClient(ApiCore core)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class EntryRequest
    {
        public JsonElement Entry { get; set; }

        public bool Unresolved { get; set; }
    }

    private sealed class BlobRequest
    {
        public string Sha256 { get; set; } = string.Empty;

        public long SizeBytes { get; set; }

        public string? ContentType { get; set; }

        public bool Sealed { get; set; }
    }

    /// <summary>
    /// Selects the unresolved entries and their transitive dependency closure from a working-store journal and
    /// compacts them into a self-contained, valid journal fragment (sequences renumbered from 1, dependencies
    /// remapped, chain rehashed) suitable for staging. Throws when a named unresolved key is not in the journal.
    /// </summary>
    public static IReadOnlyList<OfflinePendingEntryDeclaration> BuildFragment(
        IReadOnlyList<SyncJournalEntry> journal, IReadOnlyCollection<Guid> unresolvedIdempotencyKeys)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(unresolvedIdempotencyKeys);
        if (unresolvedIdempotencyKeys.Count == 0)
        {
            throw new OfflineSyncClientException("A pending sync batch needs at least one unresolved entry.");
        }

        SyncJournal.Validate(journal);
        var byKey = journal.ToDictionary(e => e.IdempotencyKey);
        foreach (var key in unresolvedIdempotencyKeys)
        {
            if (!byKey.ContainsKey(key))
            {
                throw new OfflineSyncClientException($"The unresolved entry {key} is not in the journal.");
            }
        }

        var sequenceBySequence = journal.ToDictionary(e => e.Sequence, e => e);
        var unresolvedSequences = unresolvedIdempotencyKeys.Select(key => byKey[key].Sequence).ToHashSet();
        var included = new HashSet<long>();
        var queue = new Queue<long>(unresolvedSequences);
        while (queue.Count > 0)
        {
            var sequence = queue.Dequeue();
            if (!included.Add(sequence))
            {
                continue;
            }

            foreach (var dependency in sequenceBySequence[sequence].Dependencies)
            {
                if (!included.Contains(dependency))
                {
                    queue.Enqueue(dependency);
                }
            }
        }

        var remove = journal.Where(e => !included.Contains(e.Sequence)).Select(e => e.IdempotencyKey).ToList();
        var compacted = SyncJournal.Rebuild(journal, remove);
        var unresolvedKeys = unresolvedIdempotencyKeys.ToHashSet();
        return [.. compacted.Select(e => new OfflinePendingEntryDeclaration(e, unresolvedKeys.Contains(e.IdempotencyKey)))];
    }

    public async Task<(OfflinePendingBatchState State, bool Created)> CreateOrResumeAsync(
        Guid batchId, Guid journalId, Guid deviceId, string? deviceName,
        IReadOnlyList<OfflinePendingEntryDeclaration> entries, IReadOnlyList<OfflinePendingBlobDeclaration>? blobs = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            throw new OfflineSyncClientException("A pending sync batch needs at least one journal entry.");
        }

        var href = await PendingBatchesHrefAsync(cancellationToken);
        var body = new
        {
            batchId,
            journalId,
            deviceId,
            deviceName,
            entries = entries.Select(e => new EntryRequest
            {
                Entry = JsonSerializer.SerializeToElement(e.Entry, SyncJson.Options),
                Unresolved = e.Unresolved,
            }).ToList(),
            blobs = blobs?.Select(b => new BlobRequest
            {
                Sha256 = b.Sha256,
                SizeBytes = b.SizeBytes,
                ContentType = b.ContentType,
                Sealed = b.Sealed,
            }).ToList(),
        };
        using var content = JsonContent.Create(body, options: SyncJson.Options);
        using var response = await core.Http.PostAsync(href, content, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The pending sync batch could not be created.", cancellationToken);
        var state = ParseBatch(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
        return (state, response.StatusCode == System.Net.HttpStatusCode.Created);
    }

    /// <summary>Lists the caller's active staged pending batches (other devices and this one).</summary>
    public async Task<IReadOnlyList<OfflinePendingBatchSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var href = await PendingBatchesHrefAsync(cancellationToken);
        using var response = await core.Http.GetAsync(href, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The pending sync batches could not be listed.", cancellationToken);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var result = new List<OfflinePendingBatchSummary>();
        if (json.TryGetProperty("batches", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                result.Add(new OfflinePendingBatchSummary(
                    GuidOf(row, "batchId"),
                    GuidOf(row, "journalId"),
                    GuidOf(row, "deviceId"),
                    Str(row, "deviceName") ?? string.Empty,
                    Moment(row, "createdAt") ?? default,
                    Moment(row, "updatedAt") ?? default,
                    Moment(row, "expiresAt") ?? default,
                    Int(row, "entryCount"),
                    Int(row, "unresolvedCount"),
                    Int(row, "blobCount"),
                    ApiCore.ParseLinks(row)?.Href("self")
                        ?? throw new OfflineSyncClientException("A pending batch row advertised no 'self' rel."))
                {
                    EntriesHash = Str(row, "entriesHash") ?? string.Empty,
                });
            }
        }

        return result;
    }

    public async Task<OfflinePendingBatchState> RefreshAsync(OfflinePendingBatchState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var response = await core.Http.GetAsync(state.SelfHref, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The pending sync batch could not be read.", cancellationToken);
        return ParseBatch(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
    }

    /// <summary>Reads one staged pending batch by its advertised self address.</summary>
    public async Task<OfflinePendingBatchState> GetAsync(string selfHref, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(selfHref))
        {
            throw new OfflineSyncClientException("Reading a pending sync batch needs its advertised self href.");
        }

        using var response = await core.Http.GetAsync(selfHref, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The pending sync batch could not be read.", cancellationToken);
        return ParseBatch(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
    }

    public async Task<OfflinePendingBatchState> ConfirmBlobAsync(OfflinePendingBlobState blob, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (blob.ConfirmHref is not { Length: > 0 } href)
        {
            throw new OfflineSyncClientException($"Pending blob '{blob.Sha256}' has no confirm link.");
        }

        using var response = await core.Http.PutAsync(href, null, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The staged pending blob could not be confirmed.", cancellationToken);
        return ParseBatch(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
    }

    /// <summary>Uploads every missing blob to its presigned address and confirms it, streaming the content.</summary>
    public async Task<OfflinePendingBatchState> UploadMissingBlobsAsync(
        OfflinePendingBatchState state,
        Func<OfflinePendingBlobState, CancellationToken, Task<Stream?>> openBlob,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(openBlob);
        var current = state;
        foreach (var blob in state.Blobs.Where(b => b.UploadedAt is null))
        {
            if (blob.UploadUrl is not { Length: > 0 } uploadUrl)
            {
                throw new OfflineSyncClientException($"Pending blob '{blob.Sha256}' has no upload URL.");
            }

            await using var stream = await openBlob(blob, cancellationToken)
                ?? throw new OfflineSyncClientException($"The local content for pending blob '{blob.Sha256}' was not found.");
            using var content = new StreamContent(stream);
            if (blob.ContentType is { Length: > 0 } type && MediaTypeHeaderValue.TryParse(type, out var parsed))
            {
                content.Headers.ContentType = parsed;
            }

            using var put = await ApiCore.Anonymous.PutAsync(uploadUrl, content, cancellationToken);
            put.EnsureSuccessStatusCode();
            var currentBlob = current.Blobs.FirstOrDefault(b => string.Equals(b.Sha256, blob.Sha256, StringComparison.Ordinal)) ?? blob;
            current = await ConfirmBlobAsync(currentBlob, cancellationToken);
        }

        return current;
    }

    /// <summary>Downloads an uploaded blob's opaque bytes from its presigned download address.</summary>
    public async Task<byte[]> DownloadBlobAsync(OfflinePendingBlobState blob, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (blob.DownloadUrl is not { Length: > 0 } downloadUrl)
        {
            throw new OfflineSyncClientException($"Pending blob '{blob.Sha256}' is not uploaded yet or has no download URL.");
        }

        using var response = await ApiCore.Anonymous.GetAsync(ApiCore.ResolveContentUrl(downloadUrl), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>Explicitly discards a staged pending batch (its rows and staged objects).</summary>
    public async Task DiscardAsync(string selfHref, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(selfHref))
        {
            throw new OfflineSyncClientException("Discarding a pending sync batch needs its advertised self href.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Delete, selfHref);
        using var response = await core.Http.SendAsync(request, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The pending sync batch could not be discarded.", cancellationToken);
    }

    public Task DiscardAsync(OfflinePendingBatchState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        return DiscardAsync(state.SelfHref, cancellationToken);
    }

    public Task DiscardAsync(OfflinePendingBatchSummary summary, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return DiscardAsync(summary.SelfHref, cancellationToken);
    }

    // The root advertises the staged pending-batch collection under the descriptive name `offlineSyncPendingBatches`
    // and the original `offlinePendingBatches` alias (ADR 1230 slice 6); follow whichever this server advertises.
    private async Task<string> PendingBatchesHrefAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await core.RootHrefAsync("offlineSyncPendingBatches", cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return await core.RootHrefAsync("offlinePendingBatches", cancellationToken);
        }
    }

    private static OfflinePendingBatchState ParseBatch(JsonElement json)
    {
        var blobs = new List<OfflinePendingBlobState>();
        if (json.TryGetProperty("blobs", out var blobRows) && blobRows.ValueKind == JsonValueKind.Array)
        {
            foreach (var blob in blobRows.EnumerateArray())
            {
                blobs.Add(new OfflinePendingBlobState(
                    Str(blob, "sha256") ?? string.Empty,
                    blob.TryGetProperty("sizeBytes", out var size) && size.TryGetInt64(out var sizeValue) ? sizeValue : 0,
                    Str(blob, "contentType"),
                    blob.TryGetProperty("sealed", out var sealedValue) && sealedValue.ValueKind == JsonValueKind.True,
                    Moment(blob, "uploadedAt"),
                    Str(blob, "uploadUrl"),
                    Str(blob, "downloadUrl"),
                    ApiCore.ParseLinks(blob)?.Href("confirm")));
            }
        }

        var entries = new List<OfflinePendingEntryState>();
        if (json.TryGetProperty("entries", out var entryRows) && entryRows.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entryRows.EnumerateArray())
            {
                entries.Add(new OfflinePendingEntryState(
                    entry.TryGetProperty("sequence", out var seq) && seq.TryGetInt64(out var seqValue) ? seqValue : 0,
                    GuidOf(entry, "idempotencyKey"),
                    Int(entry, "operation"),
                    entry.TryGetProperty("unresolved", out var unresolved) && unresolved.ValueKind == JsonValueKind.True,
                    Str(entry, "entryHash") ?? string.Empty,
                    Str(entry, "entryJson") ?? string.Empty));
            }
        }

        return new OfflinePendingBatchState(
            GuidOf(json, "batchId"),
            GuidOf(json, "journalId"),
            GuidOf(json, "deviceId"),
            Str(json, "deviceName") ?? string.Empty,
            Str(json, "entriesHash") ?? string.Empty,
            Moment(json, "createdAt") ?? default,
            Moment(json, "updatedAt") ?? default,
            Moment(json, "expiresAt") ?? default,
            entries,
            blobs,
            ApiCore.ParseLinks(json)?.Href("self")
                ?? throw new OfflineSyncClientException("A pending sync batch advertised no 'self' rel."));
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Guid GuidOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var id)
            ? id
            : Guid.Empty;

    private static int Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static DateTimeOffset? Moment(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), out var parsed)
            ? parsed
            : null;
}
