namespace Alcifra.ApiClient.Offline;

/// <summary>A content blob declared to a staged pending-sync batch (ADR 1230 slice 6).</summary>
public sealed record OfflinePendingBlobDeclaration(
    string Sha256, long SizeBytes, string? ContentType = null, bool Sealed = false);

/// <summary>One journal entry selected for a staged pending-sync batch: unresolved, or included only as a dependency.</summary>
public sealed record OfflinePendingEntryDeclaration(SyncJournalEntry Entry, bool Unresolved = true);

/// <summary>One declared pending blob's staging state in a pending-batch resource.</summary>
public sealed record OfflinePendingBlobState(
    string Sha256, long SizeBytes, string? ContentType, bool Sealed, DateTimeOffset? UploadedAt,
    string? UploadUrl, string? DownloadUrl, string? ConfirmHref);

/// <summary>One journal entry of a pending-sync batch as the resource returns it.</summary>
public sealed record OfflinePendingEntryState(
    long Sequence, Guid IdempotencyKey, int Operation, bool Unresolved, string EntryHash, string EntryJson)
{
    /// <summary>Parses the canonical journal line back into the typed entry model (ADR 1114).</summary>
    public SyncJournalEntry Entry() => SyncJournal.ParseLine(EntryJson);
}

/// <summary>The current state of one staged pending-sync batch (ADR 1230 slice 6).</summary>
public sealed record OfflinePendingBatchState(
    Guid BatchId, Guid JournalId, Guid DeviceId, string DeviceName, string EntriesHash,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset ExpiresAt,
    IReadOnlyList<OfflinePendingEntryState> Entries, IReadOnlyList<OfflinePendingBlobState> Blobs,
    string SelfHref);

/// <summary>One row of the user's pending-sync batch listing (desktop's pending list, phone's refresh check).</summary>
public sealed record OfflinePendingBatchSummary(
    Guid BatchId, Guid JournalId, Guid DeviceId, string DeviceName,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset ExpiresAt,
    int EntryCount, int UnresolvedCount, int BlobCount, string SelfHref)
{
    /// <summary>Lowercase SHA-256 hex over the staged entries in sequence order (the batch's content key), when the listing carries it.</summary>
    public string EntriesHash { get; init; } = string.Empty;

    /// <summary>True when the staging device could not resolve at least one entry (a conflict or refusal waiting for this device).</summary>
    public bool HasUnresolved => UnresolvedCount > 0;
}
