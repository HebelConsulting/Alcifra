using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.OfflineSync;

/// <summary>Who signed a batch (ADR 1231, slice 3): a signed-in user's device or a registered source exporter.</summary>
public enum OfflineSyncSignerKind
{
    User = 0,
    SourceExporter = 1,
}

/// <summary>Where an initial migration puts the imported tree (ADR 1231, slice 3).</summary>
public enum MigrationTargetKind
{
    NewRepository = 0,
    ExistingFolder = 1,
}

/// <summary>
/// One signed offline write-back batch session (ADR 1230): the client-signed header and signature, durable
/// upload/apply state that lets an interrupted transfer resume, and per-entry results. One immutable batch per
/// client-signed <see cref="BatchId"/>; a changed selection is a new batch. Source-exporter migration batches
/// (ADR 1231, slice 3) share the same pipeline through <see cref="SignerKind"/>.
/// </summary>
public sealed class OfflineSyncBatch : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>Who signed this batch; the SignerKind CHECK keeps exactly one signer reference set.</summary>
    public OfflineSyncSignerKind SignerKind { get; set; }

    /// <summary>The signed-in user for a user write-back batch; null for a source-exporter batch.</summary>
    public Guid? UserId { get; set; }

    /// <summary>The registered source exporter for a migration batch; null for a user write-back batch.</summary>
    public Guid? SourceExporterId { get; set; }

    /// <summary>For a migration batch: whether it creates a new repository root or targets an existing empty folder.</summary>
    public MigrationTargetKind? MigrationTargetKind { get; set; }

    /// <summary>For ExistingFolder: the empty folder/repository root the imported tree is placed under.</summary>
    public Guid? MigrationTargetFolderId { get; set; }

    /// <summary>For NewRepository: the name of the repository root the migration creates.</summary>
    public string? MigrationTargetName { get; set; }

    /// <summary>For a source-exporter batch: the stable source archive id (origin namespace) it migrates from.</summary>
    public Guid? SourceArchiveId { get; set; }

    /// <summary>For an incremental source-exporter sync batch: the registered exporter target it synchronises.</summary>
    public Guid? SourceExporterTargetId { get; set; }

    /// <summary>The client-generated UUIDv7 batch id carried in the signed header.</summary>
    public Guid BatchId { get; set; }

    public Guid JournalId { get; set; }

    /// <summary>The client device for a user batch; null for a source-exporter batch.</summary>
    public Guid? DeviceId { get; set; }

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
