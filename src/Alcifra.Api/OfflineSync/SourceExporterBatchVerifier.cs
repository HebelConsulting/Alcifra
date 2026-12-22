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

/// <summary>The verified claims of a source-exporter batch (initial migration or incremental sync, ADR 1231/1242).</summary>
public sealed record VerifiedSourceExporterBatch(
    Guid BatchId,
    Guid JournalId,
    Guid SourceExporterId,
    Guid ServiceAccountId,
    string ExporterName,
    string SourceSystem,
    string CertificateThumbprint,
    Guid? SourceArchiveId,
    bool IsIncremental,
    Guid? SourceExporterTargetId,
    Guid? TargetRootDocumentId,
    Alcifra.Domain.OfflineSync.MigrationTargetKind? TargetKind,
    Guid? TargetFolderId,
    string? TargetName,
    long FirstSequence,
    long LastSequence,
    int EntryCount,
    string EntriesHash);

/// <summary>
/// Verifies a source-exporter-signed batch (ADR 1231, slice 3; ADR 1242, slice 4): the caller must be the active
/// CanImport service account bound to a live registered SourceExporter, the registered signing certificate must
/// verify the batch signature and the signed header must describe either an initial migration target or a registered
/// incremental target of that exporter.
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

        var isIncremental = header.SourceExporterTargetId is not null;
        Guid? targetFolderId = null;
        string? targetName = null;
        Alcifra.Domain.OfflineSync.MigrationTargetKind? domainTargetKind = null;
        if (isIncremental)
        {
            if (header.SourceExporterTargetId is not { } targetId || targetId == Guid.Empty
                || header.SourceArchiveId is not { } archiveId || archiveId == Guid.Empty
                || header.MigrationTargetKind is not null || header.MigrationTargetFolderId is not null
                || header.MigrationTargetName is not null)
            {
                throw new MigrationBatchException("An incremental migration batch must name a registered target and carry no initial-target fields.");
            }
        }
        else
        {
            if (header.SourceArchiveId == Guid.Empty)
            {
                throw new MigrationBatchException("The migration batch source archive id is not valid.");
            }

            if (header.MigrationTargetKind is not { } targetKind)
            {
                throw new MigrationBatchException("A migration batch must name its target.");
            }

            domainTargetKind = targetKind switch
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

            var allowed = isIncremental
                ? MigrationOperations.IsAllowedIncremental(entry.Operation)
                    || MigrationOperations.IsAllowedIncrementalNormal(entry.Operation)
                : MigrationOperations.IsInitialMigration(entry.Operation);
            if (!allowed)
            {
                throw new MigrationBatchException(
                    $"The migration batch carries the operation '{entry.Operation}', which is not allowed for this batch kind.");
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

        Guid? registeredTargetId = null;
        Guid? targetRootDocumentId = null;
        if (isIncremental)
        {
            var targetId = header.SourceExporterTargetId!.Value;
            var target = await dbContext.SourceExporterTargets.AsNoTracking()
                .Where(t => t.Id == targetId && t.TenantId == tenantId)
                .Select(t => new { t.SourceExporterId, t.SourceArchiveId, t.TargetRootDocumentId })
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new MigrationTargetInvalidException($"Registered exporter target {targetId} does not exist.");
            if (target.SourceExporterId != exporter.Id)
            {
                throw new MigrationExporterRefusedException("This exporter does not own the registered target.");
            }

            if (target.SourceArchiveId != header.SourceArchiveId)
            {
                throw new MigrationBatchException("The incremental batch source archive id does not match its registered target.");
            }

            registeredTargetId = targetId;
            targetRootDocumentId = target.TargetRootDocumentId;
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
            exporter.CertificateThumbprint, header.SourceArchiveId, isIncremental, registeredTargetId, targetRootDocumentId,
            domainTargetKind, targetFolderId, targetName,
            header.FirstSequence, header.LastSequence, batch.Entries.Count, header.EntriesHash);
    }
}
