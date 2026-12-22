using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>One pending entry's latest sync outcome (ADR 1230 client UI): conflicted or refused stay visible until resolved.</summary>
public sealed record OfflineEntryResult(
    string Status,
    string? ErrorCode,
    string? ErrorDetail,
    OfflineSyncConflict? Conflict,
    DateTimeOffset ObservedAt);

/// <summary>A small record of one completed sync batch (ADR 1230 lifecycle: applied/conflicted/refused counts).</summary>
public sealed record OfflineSyncReport(
    Guid BatchId,
    DateTimeOffset CompletedAt,
    int Applied,
    int Conflicted,
    int Refused,
    int Waiting);

/// <summary>
/// The persisted state of a working store's sync attempts: per-entry conflict/refusal results and the last report.
/// Kept sealed in <c>sync/state.json</c> beside the journal; applied entries are removed from it when they leave the
/// journal.
/// </summary>
public sealed class OfflineSyncState
{
    private const string FileName = "state.json";

    public Dictionary<Guid, OfflineEntryResult> Entries { get; set; } = [];

    public OfflineSyncReport? LastReport { get; set; }

    /// <summary>
    /// The clean batch key the user already answered for auto-sync (ADR 1230): the same pending batch is not offered
    /// again until new clean entries make a different batch. Cleared implicitly because a changed journal hashes anew.
    /// </summary>
    public string? DismissedAutoSyncKey { get; set; }

    public static async Task<OfflineSyncState> LoadAsync(OfflineWorkingStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var bytes = await store.ReadSyncStateAsync(FileName, cancellationToken);
        if (bytes is null || bytes.Length == 0)
        {
            return new OfflineSyncState();
        }

        try
        {
            return JsonSerializer.Deserialize<OfflineSyncState>(bytes, SyncJson.Options) ?? new OfflineSyncState();
        }
        catch (JsonException exception)
        {
            throw new SyncFormatException("The offline sync state is not valid JSON.", exception);
        }
    }

    public Task SaveAsync(OfflineWorkingStore store, CancellationToken cancellationToken = default) =>
        store.WriteSyncStateAsync(FileName, JsonSerializer.SerializeToUtf8Bytes(this, SyncJson.Options), cancellationToken);
}
