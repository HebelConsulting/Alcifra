using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Concurrency;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

public sealed record DocumentRenameOperationResult(Guid DocumentId, string Name, Guid Etag);

/// <summary>
/// The shared rename operation (ADR 1230 slice 4): the online <c>PUT /api/documents/{id}</c> and offline
/// write-back both validate rights, freeze/check-out state and the precondition, then rename, re-index and audit.
/// </summary>
public sealed class DocumentRenameOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    DocumentVerbs documents,
    IDocumentIndexQueue queue,
    IAuditRecorder audit)
{
    public async Task<DocumentRenameOperationResult> RenameAsync(
        Guid documentId, string name, Guid? ifMatch, AuditOfflineOrigin? origin, CancellationToken cancellationToken,
        bool requireIfMatch = false)
    {
        var document = await dbContext.Documents.SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanEditIndexData)
        {
            throw new DocumentAccessDeniedException("rename");
        }

        await access.EnsureNotFrozenAsync(documentId, cancellationToken);
        await access.EnsureNotCheckedOutByOtherAsync(documentId, cancellationToken);
        if (requireIfMatch && ifMatch is null)
        {
            throw new IfMatchRequiredException();
        }

        document.Name = name;
        try
        {
            await documents.MutateAsync(ifMatch, document, apply: () => Task.CompletedTask, cancellationToken: cancellationToken);
        }
        catch (Exception e) when (TypedFolderSave.Translate(e) is { } translated)
        {
            throw translated;
        }

        await queue.EnqueueAsync(documentId, cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentRenamed, "Document", documentId, document.Name,
            $"Renamed to '{document.Name}'", cancellationToken: cancellationToken, offlineOrigin: origin);
        return new DocumentRenameOperationResult(documentId, document.Name, document.ConcurrencyToken);
    }
}
