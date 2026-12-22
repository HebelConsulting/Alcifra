using Alcifra.Api.Hypermedia;
using Alcifra.ApiClient.Offline;

namespace Alcifra.Api.OfflineSync;

/// <summary>A blob declared by the signed batch, its staging state and (while missing) a fresh presigned upload URL.</summary>
public sealed class OfflineSyncBlobResource
{
    public string Sha256 { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    public string? ContentType { get; set; }

    public bool Received { get; set; }

    public DateTimeOffset? ReceivedAt { get; set; }

    /// <summary>Presigned PUT URL for the staging object; null once received or when the batch is complete.</summary>
    public string? UploadUrl { get; set; }

    public List<Link> Links { get; set; } = [];
}

/// <summary>One selected journal entry's current result in the batch.</summary>
public sealed class OfflineSyncEntryResource
{
    public long Sequence { get; set; }

    public Guid IdempotencyKey { get; set; }

    /// <summary>The shared <c>SyncOperationKind</c> integer.</summary>
    public int Operation { get; set; }

    /// <summary><c>pending</c>, <c>applied</c>, <c>conflicted</c>, <c>refused</c> or <c>waiting</c>.</summary>
    public string Status { get; set; } = "pending";

    public string? ErrorCode { get; set; }

    public string? Detail { get; set; }

    /// <summary>Current server item state for a conflicted entry.</summary>
    public OfflineSyncConflict? Conflict { get; set; }

    public Guid? DocumentId { get; set; }

    /// <summary>The server id assigned to an offline-created annotation, chat message or reference.</summary>
    public Guid? ServerEntityId { get; set; }

    /// <summary>Typed id mapping produced by a source-exporter migration entry (ADR 1231, slice 3).</summary>
    public string? ResultJson { get; set; }

    public string? Etag { get; set; }

    public DateTimeOffset? AppliedAt { get; set; }
}

/// <summary>
/// One offline write-back batch session (ADR 1230 slice 3): its immutable signed manifest and current staging/apply
/// state. The batch's own links are <c>self</c> (GET), <c>apply</c> (POST, while still active) and per-blob
/// <c>confirm</c> (PUT) links on the blob rows.
/// </summary>
public sealed class OfflineSyncBatchResource : HypermediaResource
{
    public Guid BatchId { get; set; }

    public Guid JournalId { get; set; }

    public Guid DeviceId { get; set; }

    public string DeviceName { get; set; } = string.Empty;

    /// <summary><c>user</c> or <c>sourceExporter</c> (ADR 1231, slice 3).</summary>
    public string SignerKind { get; set; } = "user";

    public Guid? SourceExporterId { get; set; }

    public string? SourceExporterName { get; set; }

    public string? MigrationTargetKind { get; set; }

    public Guid? MigrationTargetFolderId { get; set; }

    public string? MigrationTargetName { get; set; }

    public Guid? SourceArchiveId { get; set; }

    public Guid? SourceExporterTargetId { get; set; }

    public string CertificateThumbprint { get; set; } = string.Empty;

    /// <summary><c>active</c> or <c>completed</c>.</summary>
    public string Status { get; set; } = "active";

    public long FirstSequence { get; set; }

    public long LastSequence { get; set; }

    public int EntryCount { get; set; }

    public string EntriesHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public int AppliedCount { get; set; }

    public int ConflictedCount { get; set; }

    public int RefusedCount { get; set; }

    public int WaitingCount { get; set; }

    public int PendingCount { get; set; }

    public List<OfflineSyncBlobResource> Blobs { get; set; } = [];

    public List<OfflineSyncEntryResource> Entries { get; set; } = [];
}
