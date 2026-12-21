using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Concurrency;
using Alcifra.Api.Errors.Exceptions.Checkout;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.LegalHolds;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

/// <summary>The soft-delete outcome: the subtree root and how many documents moved to the recycle bin.</summary>
public sealed record DocumentDeleteOperationResult(Guid DocumentId, string DocumentName, int DeletedCount);

/// <summary>
/// The shared soft-delete operation (ADR 1230 slice 3): the online <c>DELETE /api/documents/{id}</c> and the
/// offline write-back applier both call this, so rights, mailbox routing, legal hold, check-out, containment and
/// audit stay one implementation.
/// </summary>
public sealed class DocumentDeleteOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    ICurrentUserAccessor currentUserAccessor,
    MailboxAddressClaims mailboxAddressClaims,
    ILegalHoldService legalHold,
    DocumentVerbs documents,
    IDocumentIndexQueue queue,
    IAuditRecorder audit)
{
    public async Task<DocumentDeleteOperationResult> DeleteAsync(
        Guid documentId, Guid? ifMatch, AuditOfflineOrigin? origin, CancellationToken cancellationToken,
        bool requireIfMatch = false)
    {
        var document = await dbContext.Documents.SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanDelete)
        {
            throw new DocumentAccessDeniedException("delete");
        }

        // Deleting a subtree containing a mailbox is a routing change — its addresses stop receiving — so it
        // needs the routing right on top of CanDelete (#703, owner-decided 2026-08-23).
        await mailboxAddressClaims.EnforceMayDeleteOrRestoreAsync(documentId, "Deleting a mailbox", cancellationToken);
        if (requireIfMatch && ifMatch is null)
        {
            throw new IfMatchRequiredException();
        }

        var toDelete = await dbContext.CollectSubtreeAsync(documentId, document, cancellationToken);

        if (await legalHold.IsFrozenAsync(documentId, cancellationToken)
            || await legalHold.AnyDirectlyHeldAsync(toDelete.Select(d => d.Id).ToList(), cancellationToken))
        {
            throw DocumentUnderLegalHoldException.ForDeletion();
        }

        if (toDelete.Any(d => d.CheckedOutByUserId is { } holder && holder != currentUserAccessor.UserId))
        {
            throw DocumentCheckedOutException.ForDeletion();
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var doc in toDelete)
        {
            doc.DeletedAt = now;
        }

        try
        {
            await documents.MutateAsync(ifMatch, document, apply: () => Task.CompletedTask, cancellationToken: cancellationToken);
        }
        catch (Exception e) when (TypedFolderSave.Translate(e) is { } translated)
        {
            throw translated;
        }

        foreach (var doc in toDelete)
        {
            await queue.EnqueueAsync(doc.Id, cancellationToken);
        }

        await audit.RecordAsync(AuditActions.DocumentDeleted, "Document", documentId, document.Name,
            toDelete.Count > 1 ? $"cascade: {toDelete.Count} items" : null,
            cancellationToken: cancellationToken, offlineOrigin: origin);
        return new DocumentDeleteOperationResult(documentId, document.Name, toDelete.Count);
    }
}
