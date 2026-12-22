using Alcifra.Api.Hypermedia;

namespace Alcifra.Api.OfflineSync;

/// <summary>One content blob declared by a staged pending-sync batch (ADR 1230 slice 6).</summary>
public sealed class OfflinePendingBlobResource
{
    public string Sha256 { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    public string? ContentType { get; set; }

    /// <summary>True when the stored object is an opaque sealed content envelope.</summary>
    public bool Sealed { get; set; }

    public DateTimeOffset? UploadedAt { get; set; }

    /// <summary>Presigned PUT address while the blob is missing.</summary>
    public string? UploadUrl { get; set; }

    /// <summary>Presigned GET address once the blob is uploaded.</summary>
    public string? DownloadUrl { get; set; }

    public List<Link> Links { get; set; } = [];
}

/// <summary>One journal entry of a staged pending-sync batch.</summary>
public sealed class OfflinePendingEntryResource
{
    public long Sequence { get; set; }

    public Guid IdempotencyKey { get; set; }

    /// <summary>The shared <c>SyncOperationKind</c> integer.</summary>
    public int Operation { get; set; }

    /// <summary>True when the staging device could not resolve this entry; false for dependency-only entries.</summary>
    public bool Unresolved { get; set; }

    public string EntryHash { get; set; } = string.Empty;

    /// <summary>The canonical journal line (typed model; ADR 1114).</summary>
    public string EntryJson { get; set; } = string.Empty;
}

/// <summary>
/// One staged pending-sync batch (ADR 1230 slice 6): a user-scoped journal fragment and its blobs, staged by one
/// device for another of the same user's devices to resolve and apply under its own signature.
/// </summary>
public sealed class OfflinePendingBatchResource : HypermediaResource
{
    public Guid BatchId { get; set; }

    public Guid JournalId { get; set; }

    public Guid DeviceId { get; set; }

    public string DeviceName { get; set; } = string.Empty;

    public string EntriesHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public int EntryCount { get; set; }

    public int UnresolvedCount { get; set; }

    public int BlobCount { get; set; }

    public List<OfflinePendingEntryResource> Entries { get; set; } = [];

    public List<OfflinePendingBlobResource> Blobs { get; set; } = [];
}

/// <summary>One row of the user's pending-sync batch list (device, time, item counts).</summary>
public sealed class OfflinePendingBatchSummaryResource : HypermediaResource
{
    public Guid BatchId { get; set; }

    public Guid JournalId { get; set; }

    public Guid DeviceId { get; set; }

    public string DeviceName { get; set; } = string.Empty;

    /// <summary>Lowercase SHA-256 hex over the staged entries in sequence order (the batch's content key).</summary>
    public string EntriesHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public int EntryCount { get; set; }

    public int UnresolvedCount { get; set; }

    public int BlobCount { get; set; }
}

/// <summary>The caller's active staged pending-sync batches.</summary>
public sealed class OfflinePendingBatchListResource : HypermediaResource
{
    public List<OfflinePendingBatchSummaryResource> Batches { get; set; } = [];
}
