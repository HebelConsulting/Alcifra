using System.Globalization;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

public sealed record DocumentVersionStartInput(
    Guid DocumentId,
    Guid TenantId,
    string DocumentName,
    Guid StorageFolderId,
    Guid MaskVersionId,
    DocumentVersionsController.CreateVersionRequest? Request);

public sealed record StartedDocumentVersion(
    DocumentVersion Version,
    Uri UploadUrl,
    DocumentVersionsController.UploadEncryption? Encryption);

/// <summary>
/// Creates a Pending version for an upload and presigns its object-storage PUT — the body shared by
/// <c>POST /api/documents/{id}/versions</c> and the combined upload start on a folder. Stages the version on the
/// scoped context; the caller owns the save and its transaction.
/// </summary>
public sealed class DocumentVersionStarter(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IObjectStorageClient objectStorage,
    Alcifra.Infrastructure.Storage.AtRestKeyService atRestKeys,
    IModuleMaskDeclarations maskDeclarations)
{
    private static readonly TimeSpan PresignedUrlExpiry = TimeSpan.FromMinutes(15);

    public async Task<StartedDocumentVersion> PrepareAsync(DocumentVersionStartInput input, CancellationToken cancellationToken)
    {
        var request = input.Request;

        // The object key carries the file extension so the stored blob keeps the correct type (ADR "Object key
        // file extension"). It comes from the request's FileExtension (the client now sends the extension
        // separately, since Document.Name no longer holds it — ADR "Extension off Document.Name"); for callers
        // that still put the extension in the name, it falls back to the name's extension.
        var fileExtension = string.IsNullOrWhiteSpace(request?.FileExtension)
            ? Path.GetExtension(input.DocumentName)
            : request.FileExtension;

        // Filing date (ADR 0520): a supplied FiledAt drives BOTH the object-key year (tenants/{t}/{filingYear}/…)
        // and CreatedAt, so an import honours the original filing date (e.g. 2003); omitted → now. Backdating (a
        // filing date before today) is an import concern and requires CanImport.
        var now = DateTimeOffset.UtcNow;
        var filedAt = now;
        if (!string.IsNullOrWhiteSpace(request?.FiledAt))
        {
            if (!DateTimeOffset.TryParse(request.FiledAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out filedAt))
            {
                throw new InvalidFilingDateException($"'{request.FiledAt}' is not a valid filing date/time.");
            }

            if (filedAt.UtcDateTime.Date < now.UtcDateTime.Date && !await access.HasImportRightAsync(cancellationToken))
            {
                throw new FilingDateBackdatingRequiresImportRightException();
            }
        }

        // The key groups by the document's storage folder (ADR 0530), bucketed by the VERSION's filing year (ADR
        // 0520) — versions of one year share a folder; the new version's id is the leaf. A backdated filing date
        // (needs CanImport) therefore also drives the bucket year, matching the version's CreatedAt.
        var versionId = Guid.NewGuid();
        // A mask with a content segment of its own (a module's, ABI 1.18; the core's sealed Password Entry, ADR 0964)
        // keeps its versions there whichever path files them, so the storage door knows them by their key.
        var objectKey = await ContentSegmentKeys.ContentKeyAsync(
            dbContext, maskDeclarations, input.TenantId, input.MaskVersionId,
            input.StorageFolderId, versionId, filedAt, fileExtension, cancellationToken);
        var uploadUrl = await objectStorage.GetPresignedUploadUrlAsync(objectKey, PresignedUrlExpiry, cancellationToken);

        // Client-side at-rest encryption (ADR 0818/B2): on a gated tenant the response tells the client to
        // encrypt before the presigned PUT and hands it the current KEK. The gate answers per object key,
        // so this is exactly the population whose SERVER-side writes the decorator already encrypts.
        Alcifra.Infrastructure.Storage.AtRestKeyService.ClientKek? clientKek = null;
        if (atRestKeys.Enabled && await atRestKeys.GatedAsync(objectKey, cancellationToken))
        {
            clientKek = await atRestKeys.ClientKekAsync(cancellationToken);
        }

        var (createdByUserId, createdByServiceAccountId) = access.GetCallerIdentity();

        // Issuing date: the client-supplied date, else the filing date (CreatedAt) by default.
        DateOnly documentDate;
        if (string.IsNullOrWhiteSpace(request?.DocumentDate))
        {
            documentDate = DateOnly.FromDateTime(filedAt.UtcDateTime);
        }
        else if (!DateOnly.TryParse(request.DocumentDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out documentDate))
        {
            throw new InvalidDocumentDateException($"'{request.DocumentDate}' is not a valid date (expected yyyy-MM-dd).");
        }

        var version = new DocumentVersion
        {
            Id = versionId,
            TenantId = input.TenantId,
            DocumentId = input.DocumentId,
            Status = DocumentVersionStatus.Pending,
            ObjectKey = objectKey,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = filedAt,
            DocumentDate = documentDate,
            Comment = string.IsNullOrWhiteSpace(request?.Comment) ? null : request.Comment.Trim(),
        };

        dbContext.DocumentVersions.Add(version);

        return new StartedDocumentVersion(version, uploadUrl, clientKek is null ? null : new DocumentVersionsController.UploadEncryption
        {
            KekGeneration = clientKek.KekGeneration,
            PublicKeyPem = clientKek.PublicKeyPem,
            OaepHash = clientKek.OaepHash,
            Type = clientKek.Type,
            WrappingCertificatePem = clientKek.WrappingCertificatePem,
        });
    }
}
