using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>What apply recorded for one selected journal entry (ADR 1230).</summary>
public enum OfflineSyncEntryStatus
{
    Pending = 0,
    Applied = 1,
    Conflicted = 2,
    Refused = 3,
    Waiting = 4,
}

/// <summary>
/// One selected journal entry of a signed offline batch (ADR 1230): its signed line, current result and server
/// id mapping. Applied entries are terminal; conflicted/refused/waiting entries are re-evaluated on a later apply.
/// </summary>
public sealed class OfflineSyncBatchEntry : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid BatchRowId { get; set; }

    public long Sequence { get; set; }

    public Guid IdempotencyKey { get; set; }

    /// <summary>The shared <c>SyncOperationKind</c> value (integer).</summary>
    public int Operation { get; set; }

    public Guid? TargetDocumentId { get; set; }

    public string EntryHash { get; set; } = string.Empty;

    /// <summary>The exact signed journal line, canonical JSON; re-parsed and hashed on apply.</summary>
    public string EntryJson { get; set; } = string.Empty;

    public OfflineSyncEntryStatus Status { get; set; }

    public string? ResultCode { get; set; }

    public string? ResultDetail { get; set; }

    /// <summary>Current server-item state for a conflicted entry, serialized from the typed conflict model.</summary>
    public string? ConflictJson { get; set; }

    public Guid? DocumentId { get; set; }

    /// <summary>The server id assigned to an offline-created annotation, chat message or reference.</summary>
    public Guid? ServerEntityId { get; set; }

    /// <summary>The typed id mapping a migration entry produced (ADR 1231, slice 3); null for ordinary write-back.</summary>
    public string? ResultJson { get; set; }

    public string? ResultEtag { get; set; }

    public DateTimeOffset? AttemptedAt { get; set; }

    public DateTimeOffset? AppliedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
