using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Certificates;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Certificates;
using Alcifra.Infrastructure.Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;
using Alcifra.Infrastructure.Certificates.Policy;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>The verified claims of one offline write-back batch (ADR 1230).</summary>
public sealed record VerifiedOfflineBatch(
    Guid BatchId, Guid JournalId, Guid DeviceId, string DeviceName, string CertificateThumbprint,
    long FirstSequence, long LastSequence, int EntryCount, string EntriesHash, string Attestation);

/// <summary>
/// Verifies a signed offline write-back batch before anything is applied (ADR 1230): the authenticated user's unrevoked
/// OfflineSigning certificate, its device, validity, tenant trust/policy and key usage, the signed header and the
/// selected entries' hash chain. Slice 3's sync endpoint calls this same verifier; here it powers the verify resource.
/// </summary>
public sealed class OfflineSigningVerifier(
    AlcifraDbContext dbContext,
    ICurrentUserAccessor currentUser,
    ICurrentTenantAccessor currentTenant,
    IObjectStorageClient storage,
    CertificateEnrolment enrolment,
    TimeProvider clock)
{
    public async Task<VerifiedOfflineBatch> VerifyAsync(OfflineSignedBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (currentUser.UserId is not { } userId || currentTenant.TenantId is not { } tenantId)
        {
            throw new OfflineSigningCertificateRefusedException("Only a signed-in user can verify an offline write-back batch.");
        }

        var header = batch.Header ?? throw new OfflineSigningBatchException("The batch has no header.");
        if (header.BatchId == Guid.Empty || header.JournalId == Guid.Empty
            || header.FirstSequence <= 0 || header.LastSequence < header.FirstSequence
            || header.DeviceId is not { } headerDeviceId || headerDeviceId == Guid.Empty
            || string.IsNullOrWhiteSpace(header.CertificateThumbprint)
            || string.IsNullOrWhiteSpace(header.EntriesHash)
            || header.SourceExporterId is not null || header.MigrationTargetKind is not null
            || header.MigrationTargetFolderId is not null || header.MigrationTargetName is not null
            || header.SourceArchiveId is not null || header.SourceExporterTargetId is not null)
        {
            throw new OfflineSigningBatchException("The batch header is incomplete or carries migration fields.");
        }

        byte[] nonce;
        try
        {
            nonce = Convert.FromBase64String(header.Nonce);
        }
        catch (FormatException)
        {
            throw new OfflineSigningBatchException("The batch nonce is not base64.");
        }

        if (nonce.Length != 32)
        {
            throw new OfflineSigningBatchException("The batch nonce must be 32 bytes.");
        }

        if (batch.Entries is not { Count: > 0 })
        {
            throw new OfflineSigningBatchException("The batch carries no journal entries.");
        }

        if (batch.Entries.Select(e => e.Sequence).Distinct().Count() != batch.Entries.Count)
        {
            throw new OfflineSigningBatchException("The batch repeats a journal sequence.");
        }

        if (batch.Entries.Select(e => e.IdempotencyKey).Distinct().Count() != batch.Entries.Count)
        {
            throw new OfflineSigningBatchException("The batch repeats an idempotency key.");
        }

        foreach (var entry in batch.Entries)
        {
            try
            {
                SyncJournal.ValidateEntry(entry);
            }
            catch (SyncException exception)
            {
                throw new OfflineSigningBatchException($"The batch carries an invalid journal entry: {exception.Message}");
            }

            if (MigrationOperations.IsMigration(entry.Operation))
            {
                throw new OfflineSigningBatchException(
                    $"The user write-back batch carries the migration operation '{entry.Operation}'; migration operations require a registered source exporter.");
            }
        }

        if (header.FirstSequence != batch.Entries.Min(e => e.Sequence)
            || header.LastSequence != batch.Entries.Max(e => e.Sequence)
            || !string.Equals(header.EntriesHash, OfflineSyncBatches.EntriesHash(batch.Entries), StringComparison.OrdinalIgnoreCase))
        {
            throw new OfflineSigningBatchException("The batch header does not match the selected journal entries.");
        }

        var thumbprint = header.CertificateThumbprint.Trim().ToUpperInvariant();
        var certificates = await dbContext.EnrolledCertificates.AsNoTracking()
            .Where(c => c.Thumbprint == thumbprint && c.UserId == userId && c.Purpose == CertificatePurpose.OfflineSigning)
            .OrderBy(c => c.RevokedAt == null ? 0 : 1)
            .ToListAsync(cancellationToken);
        var certificate = certificates.FirstOrDefault()
            ?? throw new OfflineSigningCertificateRefusedException("No offline-signing certificate of yours matches this batch.");
        if (certificate.RevokedAt is not null)
        {
            throw new OfflineSigningCertificateRevokedException("This offline-signing certificate has been revoked.");
        }

        if (certificate.DeviceId != headerDeviceId)
        {
            throw new OfflineSigningCertificateRefusedException("The batch names a different device than its signing certificate is bound to.");
        }

        var now = clock.GetUtcNow();
        if (now < certificate.NotBefore || now >= certificate.NotAfter)
        {
            throw new OfflineSigningCertificateRefusedException("This offline-signing certificate is outside its validity period.");
        }

        var format = await dbContext.CertificateAttestations.AsNoTracking()
            .Where(a => a.DocumentId == certificate.DocumentId)
            .Select(a => a.Format)
            .FirstOrDefaultAsync(cancellationToken);
        var trust = await AttestationTrust.ForTenantAsync(dbContext, tenantId, storage, cancellationToken);
        if (!trust.Addresses(certificate.AttestationRootThumbprint, format))
        {
            throw new OfflineSigningCertificateRefusedException("This offline-signing certificate's key is not admitted by this tenant's attestation rules.");
        }

        var checkedPem = EnrolmentPolicy.Check(certificate.CertificatePem, CertificatePurpose.OfflineSigning);
        if (!checkedPem.Ok)
        {
            throw new OfflineSigningCertificateRefusedException(checkedPem.Refusal!);
        }

        using var leaf = checkedPem.Leaf!;
        var policy = await enrolment.CurrentPolicyAsync(cancellationToken);
        if (PolicyEnforcement.RefusalForEnrolled(policy, certificate.CertificatePem) is { } policyRefusal)
        {
            throw new OfflineSigningCertificateRefusedException(policyRefusal);
        }

        if (!OfflineSyncBatches.Verify(leaf, batch))
        {
            throw new OfflineSigningBatchException("The batch signature does not verify for its header and selected entries.");
        }

        return new VerifiedOfflineBatch(
            header.BatchId, header.JournalId, header.DeviceId!.Value, certificate.DeviceName ?? string.Empty,
            certificate.Thumbprint, header.FirstSequence, header.LastSequence, batch.Entries.Count, header.EntriesHash,
            CertificateEnrolment.StateName(trust.StateOf(certificate.AttestationRootThumbprint, format)));
    }
}
