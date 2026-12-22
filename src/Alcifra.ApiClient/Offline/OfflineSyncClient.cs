using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>One declared blob's staging state in a batch resource (ADR 1230 slice 3).</summary>
public sealed record OfflineSyncBlobState(
    string Sha256, long SizeBytes, string? ContentType, bool Received, DateTimeOffset? ReceivedAt,
    string? UploadUrl, string? ConfirmHref);

/// <summary>One selected entry's current result in a batch resource.</summary>
public sealed record OfflineSyncEntryState(
    long Sequence, Guid IdempotencyKey, int Operation, string Status, string? ErrorCode,
    OfflineSyncConflict? Conflict, Guid? DocumentId, Guid? ServerEntityId, string? Etag, DateTimeOffset? AppliedAt,
    string? ResultJson = null);

/// <summary>The current state of a signed write-back batch, parsed from its hypermedia resource.</summary>
public sealed record OfflineSyncBatchState(
    Guid BatchId, Guid JournalId, Guid DeviceId, string DeviceName, string CertificateThumbprint,
    string Status, long FirstSequence, long LastSequence, int EntryCount, string EntriesHash,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? CompletedAt,
    int AppliedCount, int ConflictedCount, int RefusedCount, int WaitingCount, int PendingCount,
    IReadOnlyList<OfflineSyncBlobState> Blobs, IReadOnlyList<OfflineSyncEntryState> Entries,
    string SelfHref, string? ApplyHref, string SignerKind = "user", Guid? SourceExporterId = null,
    Guid? SourceArchiveId = null, Guid? SourceExporterTargetId = null);

/// <summary>One registered migration target of the calling source exporter (ADR 1242, slice 4).</summary>
public sealed record SourceExporterTargetState(
    Guid Id, Guid SourceExporterId, Guid SourceArchiveId, Guid SourceRootDocumentId, Guid TargetRootDocumentId,
    DateTimeOffset CreatedAt, string? SelfHref = null, string? StateHref = null);

/// <summary>
/// The shared offline write-back client (ADR 1230 slice 3): creates or resumes a batch through the root rel,
/// uploads missing blobs through their presigned URLs and confirm links, applies through the batch's own
/// <c>apply</c> rel, and never composes a path (ADR 0543).
/// </summary>
public sealed class OfflineSyncClient(ApiCore core)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<(OfflineSyncBatchState State, bool Created)> CreateOrResumeAsync(
        OfflineSignedBatch batch, IReadOnlyList<OfflineSyncBlobDeclaration>? blobs = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var href = await core.RootHrefAsync("offlineSyncBatches", cancellationToken);
        var body = new
        {
            header = batch.Header,
            algorithm = batch.Algorithm,
            signature = batch.Signature,
            entries = batch.Entries,
            blobs = blobs?.Select(b => new { sha256 = b.Sha256, sizeBytes = b.SizeBytes, contentType = b.ContentType }).ToList(),
        };
        using var content = JsonContent.Create(body, options: SyncJson.Options);
        using var response = await core.Http.PostAsync(href, content, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The offline sync batch could not be created.", cancellationToken);
        var state = Parse(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
        return (state, response.StatusCode == System.Net.HttpStatusCode.Created);
    }

    /// <summary>Reads the calling exporter's registered migration targets through the root's <c>offlineSyncTargets</c> rel.</summary>
    public async Task<IReadOnlyList<SourceExporterTargetState>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        var href = await core.RootHrefAsync("offlineSyncTargets", cancellationToken);
        using var response = await core.Http.GetAsync(href, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The migration targets could not be read.", cancellationToken);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var targets = new List<SourceExporterTargetState>();
        if (json.RootElement.TryGetProperty("targets", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in array.EnumerateArray())
            {
                var links = ApiCore.ParseLinks(t);
                targets.Add(new SourceExporterTargetState(
                    Guid.TryParse(Str(t, "id"), out var id) ? id : Guid.Empty,
                    Guid.TryParse(Str(t, "sourceExporterId"), out var exporterId) ? exporterId : Guid.Empty,
                    Guid.TryParse(Str(t, "sourceArchiveId"), out var archiveId) ? archiveId : Guid.Empty,
                    Guid.TryParse(Str(t, "sourceRootDocumentId"), out var sourceRootId) ? sourceRootId : Guid.Empty,
                    Guid.TryParse(Str(t, "targetRootDocumentId"), out var targetRootId) ? targetRootId : Guid.Empty,
                    Moment(t, "createdAt") ?? default,
                    links?.Href("self"),
                    links?.Href("state")));
            }
        }

        return targets;
    }

    /// <summary>Reads one registered target's current server-side base state for lost-checkpoint recovery.</summary>
    public async Task<JsonElement> GetTargetStateAsync(SourceExporterTargetState target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.StateHref is not { Length: > 0 } href)
        {
            throw new OfflineSyncClientException("This registered target advertised no state link.");
        }

        using var response = await core.Http.GetAsync(href, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The target state could not be read.", cancellationToken);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        return document.RootElement.Clone();
    }

    public async Task<OfflineSyncBatchState> RefreshAsync(OfflineSyncBatchState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var response = await core.Http.GetAsync(state.SelfHref, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The offline sync batch could not be read.", cancellationToken);
        return Parse(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
    }

    public async Task<OfflineSyncBatchState> ConfirmBlobAsync(OfflineSyncBlobState blob, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (blob.ConfirmHref is not { Length: > 0 } href)
        {
            throw new OfflineSyncClientException($"Blob '{blob.Sha256}' has no confirm link.");
        }

        using var response = await core.Http.PutAsync(href, null, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The staged blob could not be confirmed.", cancellationToken);
        return Parse(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
    }

    /// <summary>
    /// Uploads every declared blob not yet received to its presigned URL and confirms it, streaming the content supplied
    /// by <paramref name="openBlob"/> through the anonymous client so no bearer token leaves the installation.
    /// </summary>
    public async Task<OfflineSyncBatchState> UploadMissingBlobsAsync(
        OfflineSyncBatchState state,
        Func<OfflineSyncBlobState, CancellationToken, Task<Stream?>> openBlob,
        CancellationToken cancellationToken = default,
        TimeSpan delayBetweenBlobs = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(openBlob);
        var current = state;
        foreach (var blob in state.Blobs.Where(b => !b.Received))
        {
            if (blob.UploadUrl is not { Length: > 0 } uploadUrl)
            {
                throw new OfflineSyncClientException($"Blob '{blob.Sha256}' has no upload URL.");
            }

            await using var stream = await openBlob(blob, cancellationToken)
                ?? throw new OfflineSyncClientException($"The local content for blob '{blob.Sha256}' was not found.");
            using var content = new StreamContent(stream);
            if (blob.ContentType is { Length: > 0 } type && MediaTypeHeaderValue.TryParse(type, out var parsed))
            {
                content.Headers.ContentType = parsed;
            }

            using var put = await ApiCore.Anonymous.PutAsync(uploadUrl, content, cancellationToken);
            put.EnsureSuccessStatusCode();
            var blobState = current.Blobs.FirstOrDefault(b => string.Equals(b.Sha256, blob.Sha256, StringComparison.Ordinal)) ?? blob;
            current = await ConfirmBlobAsync(blobState, cancellationToken);
            if (delayBetweenBlobs > TimeSpan.Zero)
            {
                await Task.Delay(delayBetweenBlobs, cancellationToken);
            }
        }

        return current;
    }

    public async Task<OfflineSyncBatchState> ApplyAsync(OfflineSyncBatchState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.ApplyHref is not { Length: > 0 } href)
        {
            throw new OfflineSyncClientException("This offline sync batch is not active and offers no apply link.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, href);
        using var response = await core.Http.SendAsync(request, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The offline sync batch could not be applied.", cancellationToken);
        return Parse(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken));
    }

    private static OfflineSyncBatchState Parse(JsonElement json)
    {
        var links = ApiCore.ParseLinks(json);
        var blobs = new List<OfflineSyncBlobState>();
        if (json.TryGetProperty("blobs", out var blobArray) && blobArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in blobArray.EnumerateArray())
            {
                var blobLinks = ApiCore.ParseLinks(b);
                blobs.Add(new OfflineSyncBlobState(
                    Str(b, "sha256") ?? string.Empty,
                    b.TryGetProperty("sizeBytes", out var size) && size.TryGetInt64(out var sizeValue) ? sizeValue : 0,
                    Str(b, "contentType"),
                    b.TryGetProperty("received", out var received) && received.ValueKind == JsonValueKind.True,
                    Moment(b, "receivedAt"),
                    Str(b, "uploadUrl"),
                    blobLinks?.Href("confirm")));
            }
        }

        var entries = new List<OfflineSyncEntryState>();
        if (json.TryGetProperty("entries", out var entryArray) && entryArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in entryArray.EnumerateArray())
            {
                OfflineSyncConflict? conflict = null;
                if (e.TryGetProperty("conflict", out var conflictElement) && conflictElement.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        conflict = JsonSerializer.Deserialize<OfflineSyncConflict>(conflictElement.GetRawText(), Json);
                    }
                    catch (JsonException exception)
                    {
                        throw new OfflineSyncClientException("A conflict response is not valid JSON.", exception);
                    }
                }

                entries.Add(new OfflineSyncEntryState(
                    e.TryGetProperty("sequence", out var seq) && seq.TryGetInt64(out var seqValue) ? seqValue : 0,
                    Guid.TryParse(Str(e, "idempotencyKey"), out var key) ? key : Guid.Empty,
                    e.TryGetProperty("operation", out var op) && op.TryGetInt32(out var opValue) ? opValue : 0,
                    Str(e, "status") ?? "pending",
                    Str(e, "errorCode"),
                    conflict,
                    Guid.TryParse(Str(e, "documentId"), out var docId) ? docId : null,
                    Guid.TryParse(Str(e, "serverEntityId"), out var entityId) ? entityId : null,
                    Str(e, "etag"),
                    Moment(e, "appliedAt"),
                    Str(e, "resultJson")));
            }
        }

        return new OfflineSyncBatchState(
            Guid.TryParse(Str(json, "batchId"), out var batchId) ? batchId : Guid.Empty,
            Guid.TryParse(Str(json, "journalId"), out var journalId) ? journalId : Guid.Empty,
            Guid.TryParse(Str(json, "deviceId"), out var deviceId) ? deviceId : Guid.Empty,
            Str(json, "deviceName") ?? string.Empty,
            Str(json, "certificateThumbprint") ?? string.Empty,
            Str(json, "status") ?? "active",
            Long(json, "firstSequence"),
            Long(json, "lastSequence"),
            Int(json, "entryCount"),
            Str(json, "entriesHash") ?? string.Empty,
            Moment(json, "createdAt") ?? default,
            Moment(json, "updatedAt") ?? default,
            Moment(json, "expiresAt") ?? default,
            Moment(json, "completedAt"),
            Int(json, "appliedCount"),
            Int(json, "conflictedCount"),
            Int(json, "refusedCount"),
            Int(json, "waitingCount"),
            Int(json, "pendingCount"),
            blobs,
            entries,
            links?.Href("self") ?? throw new InvalidOperationException("An offline sync batch advertised no 'self' rel."),
            links?.Href("apply"),
            Str(json, "signerKind") ?? "user",
            Guid.TryParse(Str(json, "sourceExporterId"), out var exporterId) ? exporterId : null,
            Guid.TryParse(Str(json, "sourceArchiveId"), out var sourceArchiveId) ? sourceArchiveId : null,
            Guid.TryParse(Str(json, "sourceExporterTargetId"), out var targetId) ? targetId : null);
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static long Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : 0;

    private static DateTimeOffset? Moment(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), out var parsed)
                ? parsed
                : null;
}

/// <summary>A blob declaration sent with a batch create/resume request.</summary>
public sealed record OfflineSyncBlobDeclaration(string Sha256, long SizeBytes, string? ContentType = null);
