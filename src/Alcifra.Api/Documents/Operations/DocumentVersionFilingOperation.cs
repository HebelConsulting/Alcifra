using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors.Exceptions.PasswordStores;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.Errors.Exceptions.Storage;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

/// <summary>What one staged server-side version filing carries (ADR 1230 slice 4).</summary>
public sealed record DocumentVersionFileInput(
    Guid DocumentId,
    string Sha256,
    string FileExtension,
    DateOnly? DocumentDate,
    TimeOnly? DocumentTime,
    string? Comment,
    Guid? ProposedVersionId,
    string SourceObjectKey,
    bool AllowDuplicate = false);

public sealed record DocumentVersionFileResult(
    Guid DocumentId, Guid VersionId, int VersionNumber, Guid DocumentEtag, bool IdReassigned);

/// <summary>
/// Files a content version whose bytes are already staged in object storage (ADR 1230 slice 4): used by offline
/// write-back for NewVersion and NewDocument's initial content. Copies the staged object to the version key, checks
/// quota, creates the Pending row and runs the one shared finalizer (hash, duplicate policy, classification,
/// version-number allocation, indexing, WORM) before recording the version-added audit event.
/// </summary>
public sealed class DocumentVersionFilingOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IObjectStorageClient storage,
    IStorageQuotaService storageQuota,
    DocumentFinalizer finalizer,
    IModuleMaskDeclarations maskDeclarations,
    IAuditRecorder audit)
{
    public Task<IReadOnlyList<(Guid Id, string Name)>> FindDuplicatesAsync(
        Guid documentId, string sha256, CancellationToken cancellationToken) =>
        finalizer.FindDuplicateDocumentsAsync(documentId, sha256, cancellationToken);

    public async Task<DocumentVersionFileResult> FileStagedAsync(
        DocumentVersionFileInput input, AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var document = await dbContext.Documents.AsNoTracking()
            .Where(d => d.Id == input.DocumentId)
            .Select(d => new { d.TenantId, d.Name, d.MaskVersionId, d.StorageFolderId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();

        if (!await access.CanEditContentAsync(input.DocumentId, cancellationToken))
        {
            throw new DocumentAccessDeniedException("add a version to");
        }

        var maskId = await dbContext.MaskVersions.Where(v => v.Id == document.MaskVersionId)
            .Select(v => (Guid?)v.MaskId).SingleOrDefaultAsync(cancellationToken);
        if (maskId is { } sealedCoreMask && (sealedCoreMask == WellKnownMaskIds.PasswordEntry || sealedCoreMask == WellKnownMaskIds.CiCdSecret))
        {
            throw new OfflineSyncContentUnsupportedException(
                "Password Entry and CI/CD Secret content keep their store APIs and are not filed through generic offline write-back.");
        }

        var isCoreSealed = maskId is { } coreSealedMask && WellKnownMaskIds.SealedContentMasks.ContainsKey(coreSealedMask);
        var requiresEnvelope = isCoreSealed
            || (maskId is { } declaredMask && maskDeclarations.SealedContent.Contains(declaredMask));

        await access.EnsureNotFrozenAsync(input.DocumentId, cancellationToken);
        await access.EnsureNotCheckedOutByOtherAsync(input.DocumentId, cancellationToken);

        var fileExtension = string.IsNullOrWhiteSpace(input.FileExtension)
            ? Path.GetExtension(document.Name)
            : input.FileExtension.Trim();
        var now = DateTimeOffset.UtcNow;
        var documentDate = input.DocumentDate ?? DateOnly.FromDateTime(now.UtcDateTime);

        var versionId = Guid.NewGuid();
        var idReassigned = false;
        if (input.ProposedVersionId is { } proposed && proposed != Guid.Empty)
        {
            if (await dbContext.DocumentVersions.IgnoreQueryFilters(["TenantFilter"]).AnyAsync(v => v.Id == proposed, cancellationToken))
            {
                idReassigned = true;
            }
            else
            {
                versionId = proposed;
            }
        }

        var objectKey = await ContentSegmentKeys.ContentKeyAsync(
            dbContext, maskDeclarations, document.TenantId, document.MaskVersionId, document.StorageFolderId, versionId, now,
            fileExtension, cancellationToken);

        var owned = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var transaction = owned;
        var copied = false;
        try
        {
            await storage.CopyObjectAsync(input.SourceObjectKey, objectKey, cancellationToken);
            copied = true;
            if (requiresEnvelope && !await CmsEnvelopeObject.IsEnvelopeAsync(storage, objectKey, cancellationToken))
            {
                throw new ContentNotSealedException();
            }

            var sizeBytes = await storage.GetObjectSizeAsync(objectKey, cancellationToken);
            if (!await storageQuota.CanStoreAsync(document.TenantId, sizeBytes, cancellationToken))
            {
                throw new StorageQuotaExceededException("This upload would exceed the tenant's storage quota.");
            }

            var (createdByUserId, createdByServiceAccountId) = access.GetCallerIdentity();
            var version = new DocumentVersion
            {
                Id = versionId,
                TenantId = document.TenantId,
                DocumentId = input.DocumentId,
                Status = DocumentVersionStatus.Pending,
                ObjectKey = objectKey,
                CreatedByUserId = createdByUserId,
                CreatedByServiceAccountId = createdByServiceAccountId,
                CreatedAt = now,
                DocumentDate = documentDate,
                DocumentTime = input.DocumentTime,
                Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment.Trim(),
            };
            dbContext.DocumentVersions.Add(version);
            await finalizer.FileAsync(version, cancellationToken, duplicates: input.AllowDuplicate ? DuplicatePolicy.Exempt : default);
            await audit.RecordAsync(AuditActions.DocumentVersionAdded, "Document", input.DocumentId, document.Name,
                $"Version {version.VersionNumber}", cancellationToken: cancellationToken, offlineOrigin: origin);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            var documentEtag = await dbContext.Documents.AsNoTracking()
                .Where(d => d.Id == input.DocumentId).Select(d => d.ConcurrencyToken).SingleAsync(cancellationToken);
            return new DocumentVersionFileResult(input.DocumentId, version.Id, version.VersionNumber ?? 0, documentEtag, idReassigned);
        }
        catch
        {
            if (copied)
            {
                try
                {
                    await storage.DeleteObjectAsync(objectKey, CancellationToken.None);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Best-effort cleanup; the transaction below still rolls back the database row.
                }
            }

            if (transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
            }

            throw;
        }
    }
}
