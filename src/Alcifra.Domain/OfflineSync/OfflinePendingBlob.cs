using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>
/// One content blob declared by a staged pending batch and its upload acknowledgment (ADR 1230 slice 6). The row is
/// a machine-managed child of the tracked batch: its only transition is missing -> uploaded after the staged object
/// was verified, and it is never edited through the API — hence not concurrency-tracked (ADR 0878, child guarded by
/// its tracked parent and a machine-owned state).
/// </summary>
public sealed class OfflinePendingBlob : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid PendingBatchRowId { get; set; }

    /// <summary>Lowercase SHA-256 hex of the plaintext content, as referenced by the journal payload.</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>The stored object's declared byte length (the plaintext length, or the sealed envelope's length).</summary>
    public long SizeBytes { get; set; }

    public string? ContentType { get; set; }

    /// <summary>True when the stored bytes are an opaque content envelope sealed to the user's certificates.</summary>
    public bool Sealed { get; set; }

    /// <summary>When the uploaded object was confirmed; null until then.</summary>
    public DateTimeOffset? UploadedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
