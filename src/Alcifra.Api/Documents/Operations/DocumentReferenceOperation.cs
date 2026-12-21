using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.References;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

public sealed record ReferenceOperationResult(DocumentReference Reference, string TargetName, bool IdReassigned = false);

public sealed record ReferenceDeleteOperationResult(Guid ReferenceId, Guid ParentFolderId, Guid TargetDocumentId, string? TargetName);

/// <summary>
/// The shared document-reference add/remove operations (ADR 1230 slice 3): the online reference endpoints and
/// the offline write-back applier use the same rights, cycle, duplicate and audit rules.
/// </summary>
public sealed class DocumentReferenceOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IAuditRecorder audit)
{
    public async Task<ReferenceOperationResult> CreateAsync(
        Guid folderId, Guid targetDocumentId, Guid? proposedId, AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        var tenantId = await dbContext.Documents.Where(d => d.Id == folderId).Select(d => (Guid?)d.TenantId).SingleOrDefaultAsync(cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();
        if (!await dbContext.Documents.AnyAsync(d => d.Id == targetDocumentId, cancellationToken))
        {
            throw new ReferenceTargetNotFoundException();
        }

        var folderRights = await access.GetCallerRightsAsync(folderId, cancellationToken);
        var targetRights = await access.GetCallerRightsAsync(targetDocumentId, cancellationToken);
        if (!folderRights.CanCreateSubItems || !targetRights.CanSee)
        {
            throw new DocumentAccessDeniedException("place references in");
        }

        if (await IsAncestorOrSelfAsync(targetDocumentId, folderId, cancellationToken))
        {
            throw new InvalidReferenceTargetException();
        }

        if (await dbContext.DocumentReferences.AnyAsync(r => r.ParentFolderId == folderId && r.TargetDocumentId == targetDocumentId, cancellationToken))
        {
            throw new ReferenceAlreadyExistsException();
        }

        Guid referenceId;
        var reassigned = false;
        if (proposedId is { } requested && requested != Guid.Empty
            && !await dbContext.DocumentReferences.IgnoreQueryFilters(["TenantFilter"]).AnyAsync(r => r.Id == requested, cancellationToken))
        {
            referenceId = requested;
        }
        else
        {
            referenceId = Guid.NewGuid();
            reassigned = proposedId is { } given && given != Guid.Empty;
        }

        var (createdByUserId, createdByServiceAccountId) = access.GetCallerIdentity();
        var reference = new DocumentReference
        {
            Id = referenceId,
            TenantId = tenantId,
            ParentFolderId = folderId,
            TargetDocumentId = targetDocumentId,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        dbContext.DocumentReferences.Add(reference);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception e) when (TypedFolderSave.Translate(e) is { } translated)
        {
            throw translated;
        }

        var targetName = await dbContext.Documents.Where(d => d.Id == targetDocumentId).Select(d => d.Name).SingleAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.ReferenceAdded, "Document", targetDocumentId, targetName,
            "Reference added", cancellationToken: cancellationToken, offlineOrigin: origin);
        return new ReferenceOperationResult(reference, targetName, reassigned);
    }

    public async Task<ReferenceDeleteOperationResult> DeleteAsync(
        Guid folderId, Guid referenceId, AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        if (!await dbContext.Documents.AnyAsync(d => d.Id == folderId, cancellationToken))
        {
            throw DocumentNotFoundException.NotFound();
        }

        if (!(await access.GetCallerRightsAsync(folderId, cancellationToken)).CanCreateSubItems)
        {
            throw new DocumentAccessDeniedException("remove references from");
        }

        var reference = await dbContext.DocumentReferences
            .SingleOrDefaultAsync(r => r.Id == referenceId && r.ParentFolderId == folderId, cancellationToken)
            ?? throw new ReferenceNotFoundException();

        dbContext.DocumentReferences.Remove(reference);
        await dbContext.SaveChangesAsync(cancellationToken);

        var targetName = await dbContext.Documents.Where(d => d.Id == reference.TargetDocumentId).Select(d => d.Name).FirstOrDefaultAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.ReferenceRemoved, "Document", reference.TargetDocumentId, targetName,
            "Reference removed", cancellationToken: cancellationToken, offlineOrigin: origin);
        return new ReferenceDeleteOperationResult(reference.Id, reference.ParentFolderId, reference.TargetDocumentId, targetName);
    }

    private async Task<bool> IsAncestorOrSelfAsync(Guid candidateAncestorId, Guid startId, CancellationToken cancellationToken)
    {
        Guid? currentId = startId;
        while (currentId is { } id)
        {
            if (id == candidateAncestorId)
            {
                return true;
            }

            currentId = await dbContext.Documents.Where(d => d.Id == id).Select(d => d.ParentId).SingleAsync(cancellationToken);
        }

        return false;
    }
}
