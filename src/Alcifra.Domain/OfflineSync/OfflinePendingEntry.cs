using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>
/// One canonical journal entry of a staged pending batch (ADR 1230 slice 6). The row is immutable after staging and
/// is a child of the tracked <see cref="OfflinePendingBatch"/> — hence not concurrency-tracked (ADR 0878, an
/// immutable machine-owned child guarded by its tracked parent).
/// </summary>
public sealed class OfflinePendingEntry : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid PendingBatchRowId { get; set; }

    public long Sequence { get; set; }

    public Guid IdempotencyKey { get; set; }

    /// <summary>The shared <c>SyncOperationKind</c> value (integer).</summary>
    public int Operation { get; set; }

    public Guid? TargetDocumentId { get; set; }

    public string EntryHash { get; set; } = string.Empty;

    /// <summary>The canonical journal line produced from the typed entry model (ADR 1114).</summary>
    public string EntryJson { get; set; } = string.Empty;

    /// <summary>Whether the staging device could not resolve this entry; dependency-only entries are false.</summary>
    public bool IsUnresolved { get; set; }
}
