using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>
/// One signed offline write-back batch session (ADR 1230): the client-signed header and signature, durable
/// upload/apply state that lets an interrupted transfer resume, and per-entry results. One immutable batch per
/// client-signed <see cref="BatchId"/>; a changed selection is a new batch.
/// </summary>
public sealed class OfflineSyncBatch : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }

    /// <summary>The client-generated UUIDv7 batch id carried in the signed header.</summary>
    public Guid BatchId { get; set; }

    public Guid JournalId { get; set; }

    public Guid DeviceId { get; set; }

    public string? DeviceName { get; set; }

    public string CertificateThumbprint { get; set; } = string.Empty;

    /// <summary>The shared <c>OfflineSignatureAlgorithm</c> value (integer, ADR 1230).</summary>
    public int Algorithm { get; set; }

    /// <summary>Base64 of the raw signature over the canonical batch header.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>Base64 of the 32-byte batch nonce.</summary>
    public string Nonce { get; set; } = string.Empty;

    public long FirstSequence { get; set; }

    public long LastSequence { get; set; }

    public string EntriesHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>When an incomplete session or a completed batch's retry record is swept (ADR 1230 slice 3).</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>The claim lease of the expiry sweep (ADR 0836): set before any staged blob or row is deleted.</summary>
    public DateTimeOffset? SweepClaimedUntil { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
