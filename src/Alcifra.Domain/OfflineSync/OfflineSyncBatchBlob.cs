using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>
/// One content blob declared by a signed offline batch and its staging acknowledgment (ADR 1230). The row is a
/// machine-managed child of the tracked batch: its only transition is Missing -> Received after the staged object
/// was verified, and it is never edited through the API — hence not concurrency-tracked (ADR 0878, child guarded
/// by its tracked parent and a machine-owned state).
/// </summary>
public sealed class OfflineSyncBatchBlob : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid BatchRowId { get; set; }

    /// <summary>Lowercase SHA-256 hex of the plaintext content.</summary>
    public string Sha256 { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    public string? ContentType { get; set; }

    public DateTimeOffset? ReceivedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
