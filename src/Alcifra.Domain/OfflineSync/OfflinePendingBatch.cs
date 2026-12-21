using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>
/// One user-scoped, unsigned pending-sync batch staged by an offline device for another of the user's devices to
/// resolve (ADR 1230 slice 6): a self-contained journal fragment of unresolved items plus their dependencies, and
/// declarations for the staged content blobs. Expires after 30 days without activity and is removed explicitly or
/// by the expiry sweep.
/// </summary>
public sealed class OfflinePendingBatch : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>The user who owns this pending store; only that user can list, read, download or discard it.</summary>
    public Guid UserId { get; set; }

    /// <summary>The client-generated UUIDv7 batch id that makes create/resume idempotent.</summary>
    public Guid BatchId { get; set; }

    /// <summary>The staging device's journal id this fragment came from.</summary>
    public Guid JournalId { get; set; }

    /// <summary>The staging device's stable id and optional display name.</summary>
    public Guid DeviceId { get; set; }

    public string? DeviceName { get; set; }

    /// <summary>Lowercase SHA-256 hex over the fragment's entry hashes in sequence order (shared with the client).</summary>
    public string EntriesHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>When the pending batch expires and the sweep removes its blobs and rows.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The claim lease of the expiry sweep (ADR 0836): set before any staged blob or row is deleted.</summary>
    public DateTimeOffset? SweepClaimedUntil { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
