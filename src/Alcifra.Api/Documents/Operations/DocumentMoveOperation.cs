using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Audience;
using Alcifra.Api.Concurrency;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Audience;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

public sealed record DocumentMoveOperationResult(Guid DocumentId, string Name, Guid ParentId, Guid Etag);

/// <summary>
/// The shared move/reparent operation (ADR 1230 slice 4): the online <c>PUT /api/documents/{id}/parent</c> and
/// offline write-back both check rights, audience, repository demotion, freeze/check-out, cycles and content
/// relocation, then reparent, re-index and audit.
/// </summary>
public sealed class DocumentMoveOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    ContentAudience audience,
    DocumentMover mover,
    DocumentVerbs documents,
    IDocumentIndexQueue queue,
    IAuditRecorder audit)
{
    public async Task<DocumentMoveOperationResult> MoveAsync(
        Guid documentId, Guid parentId, Guid? ifMatch, AuditOfflineOrigin? origin, CancellationToken cancellationToken,
        bool requireIfMatch = false)
    {
        var document = await dbContext.Documents.SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();

        if (!await dbContext.Documents.AnyAsync(d => d.Id == parentId, cancellationToken))
        {
            throw new MoveTargetNotFoundException();
        }

        var itemRights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        var targetRights = await access.GetCallerRightsAsync(parentId, cancellationToken);
        if (!itemRights.CanMove || !targetRights.CanCreateSubItems)
        {
            throw new DocumentAccessDeniedException("move");
        }

        if (!await audience.MayMoveAsync(documentId, parentId, cancellationToken))
        {
            throw new MoveRequiresBothAudiencesException();
        }

        // Moving a root document (a repository, ParentId == null) into a folder demotes the repository — a structural
        // change gated on CanManageRepositories, beyond the per-document CanMove (ADR "Repository creation endpoint").
        if (document.ParentId is null && !await access.HasManageRepositoriesRightAsync(cancellationToken))
        {
            throw new DocumentAccessDeniedException("demote a repository by moving it");
        }

        await access.EnsureNotFrozenAsync(documentId, cancellationToken);
        await access.EnsureNotCheckedOutByOtherAsync(documentId, cancellationToken);
        if (requireIfMatch && ifMatch is null)
        {
            throw new IfMatchRequiredException();
        }

        if (await IsAncestorOrSelfAsync(documentId, parentId, cancellationToken))
        {
            throw new InvalidMoveTargetException();
        }

        // Filing out of a mail inbox moves the BYTES too (#633) — before the save, so the key rewrites ride on
        // it and a refused move leaves the document addressing its original content.
        await mover.RelocateContentForMoveAsync(documentId, parentId, cancellationToken);

        document.ParentId = parentId;
        try
        {
            await documents.MutateAsync(ifMatch, document, apply: () => Task.CompletedTask, cancellationToken: cancellationToken);
        }
        catch (Exception e) when (TypedFolderSave.Translate(e) is { } translated)
        {
            throw translated;
        }
        catch (InvalidOperationException)
        {
            throw DocumentNameConflictException.OnTargetFolder();
        }

        await queue.EnqueueAsync(documentId, cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentMoved, "Document", documentId, document.Name,
            cancellationToken: cancellationToken, offlineOrigin: origin);
        return new DocumentMoveOperationResult(documentId, document.Name, parentId, document.ConcurrencyToken);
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

            currentId = await dbContext.Documents
                .Where(d => d.Id == id)
                .Select(d => d.ParentId)
                .SingleAsync(cancellationToken);
        }

        return false;
    }
}
