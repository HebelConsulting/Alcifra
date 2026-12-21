using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>
/// The durable idempotency ledger of applied offline items (ADR 1230): one append-only row per applied journal
/// idempotency key, committed in the same transaction as the change it records, so a retry in the same or a new
/// batch returns the stored mapping instead of applying again. Machine-owned and never edited — not
/// concurrency-tracked (ADR 0878, append-only exemption).
/// </summary>
public sealed class OfflineSyncItemResult : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }

    public Guid IdempotencyKey { get; set; }

    public int Operation { get; set; }

    public Guid? DocumentId { get; set; }

    public Guid? ServerEntityId { get; set; }

    public string? Etag { get; set; }

    public DateTimeOffset AppliedAt { get; set; }
}
