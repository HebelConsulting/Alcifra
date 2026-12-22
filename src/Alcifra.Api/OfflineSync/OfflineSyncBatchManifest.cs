using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Migration;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.OfflineSync;

using ApiMigrationTargetKind = Alcifra.ApiClient.Offline.MigrationTargetKind;
using DomainMigrationTargetKind = Alcifra.Domain.OfflineSync.MigrationTargetKind;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Manifest, blob-declaration and staging-key rules shared by user write-back batches (ADR 1230) and source-exporter
/// migration batches (ADR 1231, slice 3), kept out of the batch service so neither grows past the file ceiling.
/// </summary>
internal static class OfflineSyncBatchManifest
{
    public static OfflineSyncBatchHeader HeaderOf(OfflineSyncBatch batch) => new()
    {
        BatchId = batch.BatchId,
        JournalId = batch.JournalId,
        FirstSequence = batch.FirstSequence,
        LastSequence = batch.LastSequence,
        EntriesHash = batch.EntriesHash,
        DeviceId = batch.DeviceId,
        SourceExporterId = batch.SourceExporterId,
        MigrationTargetKind = batch.MigrationTargetKind is { } target
            ? (ApiMigrationTargetKind)(int)target
            : null,
        MigrationTargetFolderId = batch.MigrationTargetFolderId,
        MigrationTargetName = batch.MigrationTargetName,
        // Legacy source-exporter batches (created before slice 4) were signed without this field; the migration
        // backfilled Guid.Empty only to satisfy the stricter check. Reconstruct null so their signature stays valid.
        SourceArchiveId = batch.SourceArchiveId is { } archiveId && archiveId != Guid.Empty ? archiveId : null,
        SourceExporterTargetId = batch.SourceExporterTargetId,
        CertificateThumbprint = batch.CertificateThumbprint,
        Nonce = batch.Nonce,
    };

    public static List<OfflineSyncBlobDeclaration> ValidateBlobs(
        IReadOnlyList<OfflineSyncBlobDeclaration>? blobs, bool migration)
    {
        var result = new List<(OfflineSyncBlobDeclaration Blob, string Sha)>();
        foreach (var blob in blobs ?? [])
        {
            var sha = NormalizeSha(blob.Sha256);
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            {
                throw Invalid(migration, $"Blob '{blob.Sha256}' is not a SHA-256 hex digest.");
            }

            if (blob.SizeBytes < 0)
            {
                throw Invalid(migration, $"Blob '{sha}' cannot declare a negative size.");
            }

            var contentType = blob.ContentType?.Trim();
            if (contentType is { Length: > 255 })
            {
                throw Invalid(migration, $"Blob '{sha}' declares a content type longer than 255 characters.");
            }

            if (result.Any(b => string.Equals(b.Sha, sha, StringComparison.Ordinal)))
            {
                throw Invalid(migration, $"Blob '{sha}' is declared more than once.");
            }

            result.Add((new OfflineSyncBlobDeclaration(sha, blob.SizeBytes, contentType is { Length: > 0 } ? contentType : null), sha));
        }

        return [.. result.Select(r => r.Blob)];
    }

    public static string NormalizeSha(string sha256) => (sha256 ?? string.Empty).Trim().ToLowerInvariant();

    public static string StagingKey(
        Guid tenantId, OfflineSyncSignerKind signerKind, Guid? userId, Guid? sourceExporterId, Guid batchId, string sha256) =>
        signerKind == OfflineSyncSignerKind.SourceExporter
            ? ObjectKeyPrefixes.SourceExporterSyncUploads(tenantId, sourceExporterId!.Value) + $"{batchId:N}/{sha256}"
            : ObjectKeyPrefixes.OfflineSyncUploads(tenantId, userId!.Value) + $"{batchId:N}/{sha256}";

    public static bool SameManifest(
        OfflineSyncBatch existing, OfflineSignedBatch incoming, IReadOnlyList<OfflineSyncBatchEntry> storedEntries,
        IReadOnlyList<OfflineSyncBatchBlob> storedBlobs, IReadOnlyList<OfflineSyncBlobDeclaration> incomingBlobs)
    {
        var header = incoming.Header!;
        ApiMigrationTargetKind? existingTargetKind = existing.MigrationTargetKind is { } kind ? (ApiMigrationTargetKind)(int)kind : null;
        if (existing.JournalId != header.JournalId
            || existing.DeviceId != header.DeviceId
            || existing.SourceExporterId != header.SourceExporterId
            || existingTargetKind != header.MigrationTargetKind
            || existing.MigrationTargetFolderId != header.MigrationTargetFolderId
            || !string.Equals(existing.MigrationTargetName, header.MigrationTargetName, StringComparison.Ordinal)
            || (existing.SourceArchiveId is { } existingArchive && existingArchive != Guid.Empty ? existingArchive : null) != header.SourceArchiveId
            || existing.SourceExporterTargetId != header.SourceExporterTargetId
            || existing.FirstSequence != header.FirstSequence
            || existing.LastSequence != header.LastSequence
            || !string.Equals(existing.EntriesHash, header.EntriesHash, StringComparison.Ordinal)
            || !string.Equals(existing.Nonce, header.Nonce, StringComparison.Ordinal)
            || !string.Equals(existing.CertificateThumbprint, header.CertificateThumbprint, StringComparison.OrdinalIgnoreCase)
            || existing.Algorithm != (int)incoming.Algorithm
            || !string.Equals(existing.Signature, incoming.Signature, StringComparison.Ordinal))
        {
            return false;
        }

        var ordered = incoming.Entries.OrderBy(e => e.Sequence).ToList();
        if (ordered.Count != storedEntries.Count)
        {
            return false;
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var incomingEntry = ordered[i];
            var stored = storedEntries[i];
            if (stored.Sequence != incomingEntry.Sequence
                || stored.IdempotencyKey != incomingEntry.IdempotencyKey
                || stored.Operation != (int)incomingEntry.Operation
                || !string.Equals(stored.EntryHash, incomingEntry.Hash ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(stored.EntryJson, SyncJournal.SerializeEntry(incomingEntry), StringComparison.Ordinal))
            {
                return false;
            }
        }

        var expectedBlobs = incomingBlobs.OrderBy(b => b.Sha256, StringComparer.Ordinal).ToList();
        if (storedBlobs.Count != expectedBlobs.Count)
        {
            return false;
        }

        for (var i = 0; i < storedBlobs.Count; i++)
        {
            var stored = storedBlobs[i];
            var incomingBlob = expectedBlobs[i];
            if (!string.Equals(stored.Sha256, incomingBlob.Sha256, StringComparison.Ordinal)
                || stored.SizeBytes != incomingBlob.SizeBytes
                || !string.Equals(stored.ContentType, incomingBlob.ContentType, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static Exception Invalid(bool migration, string message) =>
        migration ? new MigrationBatchException(message) : new OfflineSigningBatchException(message);
}
