using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alcifra.ApiClient.Offline;

/// <summary>Where an initial migration places the imported tree (ADR 1231, slice 3).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MigrationTargetKind>))]
public enum MigrationTargetKind
{
    [JsonStringEnumMemberName("newRepository")]
    NewRepository,

    [JsonStringEnumMemberName("existingFolder")]
    ExistingFolder,
}

/// <summary>
/// The signed header of one offline write-back batch (ADR 1230): the batch and journal it belongs to, its selected
/// entry range and hash, the device, the signing certificate and the client's nonce. The signature covers the canonical
/// JSON of this header only — a changed selection, range or nonce needs a new signature.
/// </summary>
public sealed record OfflineSyncBatchHeader
{
    public Guid BatchId { get; init; }

    public Guid JournalId { get; init; }

    public long FirstSequence { get; init; }

    public long LastSequence { get; init; }

    /// <summary>Lowercase SHA-256 hex over the selected entries' own hashes, ordered by sequence (see <see cref="OfflineSyncBatches.EntriesHash"/>).</summary>
    public string EntriesHash { get; init; } = string.Empty;

    /// <summary>The device id for a user write-back batch; null for a source-exporter migration batch.</summary>
    public Guid? DeviceId { get; init; }

    /// <summary>The registered source exporter for a migration batch (ADR 1231, slice 3); null for user write-back.</summary>
    public Guid? SourceExporterId { get; init; }

    /// <summary>Where a migration batch places its imported tree; null for user write-back.</summary>
    public MigrationTargetKind? MigrationTargetKind { get; init; }

    /// <summary>The empty target folder for an ExistingFolder migration; null for a NewRepository or user batch.</summary>
    public Guid? MigrationTargetFolderId { get; init; }

    /// <summary>The new repository root name for a NewRepository migration; null otherwise.</summary>
    public string? MigrationTargetName { get; init; }

    /// <summary>For a source-exporter batch: the stable source archive id (origin namespace) it migrates from.</summary>
    public Guid? SourceArchiveId { get; init; }

    /// <summary>For an incremental source-exporter batch: the registered exporter target it synchronises.</summary>
    public Guid? SourceExporterTargetId { get; init; }

    /// <summary>The signing certificate's SHA-256 thumbprint, uppercase hex as the certificate registry names it.</summary>
    public string CertificateThumbprint { get; init; } = string.Empty;

    /// <summary>Base64 of the batch's random nonce; a retry of the same signed batch reuses it.</summary>
    public string Nonce { get; init; } = string.Empty;

    /// <summary>The exact bytes the device key signs (compact typed JSON in declaration order).</summary>
    public byte[] CanonicalBytes() => JsonSerializer.SerializeToUtf8Bytes(this, SyncJson.Options);
}

/// <summary>A signed sync batch as the client sends it and the server verifies it.</summary>
public sealed record OfflineSignedBatch
{
    public OfflineSyncBatchHeader Header { get; init; } = new();

    public OfflineSignatureAlgorithm Algorithm { get; init; }

    /// <summary>Base64 of the raw signature over <see cref="OfflineSyncBatchHeader.CanonicalBytes"/>.</summary>
    public string Signature { get; init; } = string.Empty;

    public IReadOnlyList<SyncJournalEntry> Entries { get; init; } = [];
}

/// <summary>A device's offline-signing key. <see cref="SignAsync"/> asks for user presence on every call (PIN, touch, OS prompt); nothing is cached.</summary>
public interface IOfflineSigningKey
{
    /// <summary>The enrolled signing certificate (public half).</summary>
    X509Certificate2 Certificate { get; }

    /// <summary>The stable device id this key is bound to.</summary>
    Guid DeviceId { get; }

    /// <summary>Signs once, after requiring fresh user presence (ADR 1230: never covered by a session unlock).</summary>
    Task<byte[]> SignAsync(OfflineSignatureAlgorithm algorithm, byte[] data, CancellationToken cancellationToken = default);
}

/// <summary>Preparing and signing one batch, so the flow prompts the user once for the whole selection (ADR 1230).</summary>
public sealed class OfflineBatchSigner(IOfflineSigningKey key)
{
    public IOfflineSigningKey Key { get; } = key ?? throw new ArgumentNullException(nameof(key));

    /// <summary>Builds the header and signs it once; the returned batch can be retried after a network failure unchanged.</summary>
    public async Task<OfflineSignedBatch> SignAsync(
        Guid journalId,
        IReadOnlyList<SyncJournalEntry> entries,
        Guid? batchId = null,
        byte[]? nonce = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            throw new OfflineSigningException("A sync batch needs at least one journal entry.");
        }

        if (entries.Select(e => e.Sequence).Distinct().Count() != entries.Count)
        {
            throw new OfflineSigningException("A sync batch cannot carry the same journal sequence twice.");
        }

        foreach (var entry in entries)
        {
            SyncJournal.ValidateEntry(entry);   // each selected entry's own schema and hash; a subset need not be a full chain
        }

        var ordered = entries.OrderBy(e => e.Sequence).ToList();
        var certificate = Key.Certificate;
        var algorithm = OfflineSignature.AlgorithmFor(certificate);
        var header = new OfflineSyncBatchHeader
        {
            BatchId = batchId ?? Guid.CreateVersion7(),
            JournalId = journalId,
            FirstSequence = ordered[0].Sequence,
            LastSequence = ordered[^1].Sequence,
            EntriesHash = OfflineSyncBatches.EntriesHash(ordered),
            DeviceId = Key.DeviceId,
            CertificateThumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
            Nonce = Convert.ToBase64String(nonce ?? RandomNumberGenerator.GetBytes(32)),
        };
        var signature = await Key.SignAsync(algorithm, header.CanonicalBytes(), cancellationToken);
        return new OfflineSignedBatch
        {
            Header = header,
            Algorithm = algorithm,
            Signature = Convert.ToBase64String(signature),
            Entries = ordered,
        };
    }
}

/// <summary>The canonical entry-set hash and header construction shared by the client signer and the server verifier.</summary>
public static class OfflineSyncBatches
{
    /// <summary>Lowercase SHA-256 hex over the selected entries' own hashes, one per line in sequence order.</summary>
    public static string EntriesHash(IEnumerable<SyncJournalEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var lines = string.Concat(entries.OrderBy(e => e.Sequence).Select(e => e.Hash ?? string.Empty).Select(hash => hash + "\n"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines)));
    }

    /// <summary>Verifies a signed batch against a certificate (signature, header binding, entries and their hashes).</summary>
    public static bool Verify(X509Certificate2 certificate, OfflineSignedBatch batch)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Header is null || batch.Entries is null || batch.Entries.Count == 0
            || !string.Equals(batch.Header.CertificateThumbprint, Convert.ToHexString(SHA256.HashData(certificate.RawData)), StringComparison.OrdinalIgnoreCase)
            || batch.Header.FirstSequence != batch.Entries.Min(e => e.Sequence)
            || batch.Header.LastSequence != batch.Entries.Max(e => e.Sequence)
            || !string.Equals(batch.Header.EntriesHash, EntriesHash(batch.Entries), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(batch.Signature);
        }
        catch (FormatException)
        {
            return false;
        }

        return OfflineSignature.Verify(certificate, batch.Algorithm, batch.Header.CanonicalBytes(), signature);
    }
}
