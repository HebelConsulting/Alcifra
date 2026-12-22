using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Migration;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.SourceExporters;
using Alcifra.Infrastructure.Certificates;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>The verified claims of a source-exporter migration batch (ADR 1231, slice 3).</summary>
public sealed record VerifiedSourceExporterBatch(
    Guid BatchId,
    Guid JournalId,
    Guid SourceExporterId,
    Guid ServiceAccountId,
    string ExporterName,
    string SourceSystem,
    string CertificateThumbprint,
    Alcifra.Domain.OfflineSync.MigrationTargetKind TargetKind,
    Guid? TargetFolderId,
    string? TargetName,
    long FirstSequence,
    long LastSequence,
    int EntryCount,
    string EntriesHash);

/// <summary>
/// Verifies a source-exporter-signed migration batch (ADR 1231, slice 3): the caller must be the active
/// CanImport service account bound to a live registered SourceExporter, the registered signing certificate must
/// verify the batch signature, every entry must be a migration operation, and the signed target header must be
/// well-shaped. No user or device identity participates.
/// </summary>
public sealed class SourceExporterBatchVerifier(
    AlcifraDbContext dbContext,
    ICurrentServiceAccountAccessor currentServiceAccount,
    ICurrentTenantAccessor currentTenant,
    TimeProvider clock)
{
    public async Task<VerifiedSourceExporterBatch> VerifyAsync(OfflineSignedBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (currentServiceAccount.ServiceAccountId is not { } serviceAccountId || currentTenant.TenantId is not { } tenantId)
        {
            throw new MigrationExporterRefusedException("Only a service account acting as a registered source exporter can verify a migration batch.");
        }

        var header = batch.Header ?? throw new MigrationBatchException("The migration batch has no header.");
        if (header.BatchId == Guid.Empty || header.JournalId == Guid.Empty
            || header.FirstSequence <= 0 || header.LastSequence < header.FirstSequence
            || header.SourceExporterId is not { } exporterId || exporterId == Guid.Empty
            || header.DeviceId is not null
            || string.IsNullOrWhiteSpace(header.CertificateThumbprint)
            || string.IsNullOrWhiteSpace(header.EntriesHash))
        {
            throw new MigrationBatchException("The migration batch header is incomplete or mixes user and exporter fields.");
        }

        if (header.MigrationTargetKind is not { } targetKind)
        {
            throw new MigrationBatchException("A migration batch must name its target.");
        }

        Guid? targetFolderId;
        string? targetName;
        var domainTargetKind = targetKind switch
        {
            MigrationTargetKind.NewRepository when header.MigrationTargetFolderId is null && !string.IsNullOrWhiteSpace(header.MigrationTargetName) =>
                Alcifra.Domain.OfflineSync.MigrationTargetKind.NewRepository,
            MigrationTargetKind.ExistingFolder when header.MigrationTargetFolderId is { } folderId && folderId != Guid.Empty && header.MigrationTargetName is null =>
                Alcifra.Domain.OfflineSync.MigrationTargetKind.ExistingFolder,
            _ => throw new MigrationBatchException("The migration target header does not match its target kind."),
        };
        targetFolderId = domainTargetKind == Alcifra.Domain.OfflineSync.MigrationTargetKind.ExistingFolder ? header.MigrationTargetFolderId : null;
        targetName = domainTargetKind == Alcifra.Domain.OfflineSync.MigrationTargetKind.NewRepository ? header.MigrationTargetName : null;
        if (targetName is { } name && (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 500))
        {
            throw new MigrationTargetInvalidException("A new migration repository needs a name of at most 500 characters.");
        }

        byte[] nonce;
        try
        {
            nonce = Convert.FromBase64String(header.Nonce);
        }
        catch (FormatException)
        {
            throw new MigrationBatchException("The migration batch nonce is not base64.");
        }

        if (nonce.Length != 32)
        {
            throw new MigrationBatchException("The migration batch nonce must be 32 bytes.");
        }

        if (batch.Entries is not { Count: > 0 })
        {
            throw new MigrationBatchException("The migration batch carries no journal entries.");
        }

        if (batch.Entries.Select(e => e.Sequence).Distinct().Count() != batch.Entries.Count)
        {
            throw new MigrationBatchException("The migration batch repeats a journal sequence.");
        }

        if (batch.Entries.Select(e => e.IdempotencyKey).Distinct().Count() != batch.Entries.Count)
        {
            throw new MigrationBatchException("The migration batch repeats an idempotency key.");
        }

        foreach (var entry in batch.Entries)
        {
            try
            {
                SyncJournal.ValidateEntry(entry);
            }
            catch (SyncException exception)
            {
                throw new MigrationBatchException($"The migration batch carries an invalid journal entry: {exception.Message}");
            }

            if (!MigrationOperations.IsMigration(entry.Operation))
            {
                throw new MigrationBatchException(
                    $"The migration batch carries the ordinary write-back operation '{entry.Operation}', which is not a migration operation.");
            }
        }

        if (header.FirstSequence != batch.Entries.Min(e => e.Sequence)
            || header.LastSequence != batch.Entries.Max(e => e.Sequence)
            || !string.Equals(header.EntriesHash, OfflineSyncBatches.EntriesHash(batch.Entries), StringComparison.OrdinalIgnoreCase))
        {
            throw new MigrationBatchException("The migration batch header does not match the selected journal entries.");
        }

        var exporter = await dbContext.SourceExporters.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == exporterId && e.TenantId == tenantId, cancellationToken)
            ?? throw new MigrationExporterRefusedException("No source exporter with this id is registered for the tenant.");
        if (exporter.RevokedAt is not null)
        {
            throw new MigrationExporterRefusedException("This source exporter is revoked.");
        }

        if (exporter.ServiceAccountId != serviceAccountId)
        {
            throw new MigrationExporterRefusedException("This source exporter is bound to a different service account.");
        }

        var account = await dbContext.ServiceAccounts.AsNoTracking()
            .Where(s => s.Id == serviceAccountId && s.TenantId == tenantId)
            .Select(s => new { s.IsActive, s.CanImport })
            .SingleOrDefaultAsync(cancellationToken);
        if (account is not { IsActive: true, CanImport: true })
        {
            throw new MigrationExporterRefusedException("The source exporter's service account must be active and hold the Import right.");
        }

        var thumbprint = header.CertificateThumbprint.Trim().ToUpperInvariant();
        if (!string.Equals(thumbprint, exporter.CertificateThumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new MigrationExporterRefusedException("The batch certificate thumbprint does not match the registered source exporter.");
        }

        var checkedPem = EnrolmentPolicy.CheckSourceExporter(exporter.CertificatePem, clock.GetUtcNow());
        if (!checkedPem.Ok)
        {
            throw new MigrationExporterRefusedException(checkedPem.Refusal!);
        }

        using var leaf = checkedPem.Leaf!;
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(leaf.RawData)), exporter.CertificateThumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new MigrationExporterRefusedException("The registered source-exporter certificate no longer matches its recorded thumbprint.");
        }

        if (!OfflineSyncBatches.Verify(leaf, batch))
        {
            throw new MigrationBatchException("The migration batch signature does not verify for its header and selected entries.");
        }

        return new VerifiedSourceExporterBatch(
            header.BatchId, header.JournalId, exporter.Id, serviceAccountId, exporter.Name, exporter.SourceSystem,
            exporter.CertificateThumbprint, domainTargetKind, targetFolderId, targetName,
            header.FirstSequence, header.LastSequence, batch.Entries.Count, header.EntriesHash);
    }
}
