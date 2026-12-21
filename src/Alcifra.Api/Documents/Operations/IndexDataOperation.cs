using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Concurrency;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

/// <summary>What one shared index-data write produced: the document, its name and the new document ETag token.</summary>
public sealed record IndexDataOperationResult(Guid DocumentId, string DocumentName, Guid Etag);

/// <summary>
/// The shared index-data write (ADR 1230 slice 3): the online <c>PUT …/index-data</c> and the offline write-back
/// applier both call this, so rights, gates, validation, the one-transaction save and audit cannot drift apart.
/// </summary>
public sealed class IndexDataOperation(
    AlcifraDbContext dbContext,
    IndexDataWriter indexData,
    DocumentAccessService access,
    DocumentVerbs documents,
    IDocumentIndexQueue queue,
    IAuditRecorder audit)
{
    public async Task<IndexDataOperationResult> ReplaceAsync(
        Guid documentId,
        IReadOnlyList<DocumentMetadataController.SetFieldValueGroup> fields,
        bool confirmDuplicateClaims,
        Guid? ifMatch,
        AuditOfflineOrigin? origin,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var document = await dbContext.Documents.SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();

        if (!await access.CanEditIndexDataAsync(documentId, cancellationToken))
        {
            throw new DocumentAccessDeniedException("edit index data on");
        }

        await access.EnsureNotFrozenAsync(documentId, cancellationToken);
        await access.EnsureNotCheckedOutByOtherAsync(documentId, cancellationToken);

        await indexData.ApplyAsync(document, fields, confirmDuplicateClaims, cancellationToken);
        try
        {
            await documents.MutateAsync(ifMatch, document, apply: () => Task.CompletedTask, cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new FieldValueInvalidException(ex.Message);
        }

        await queue.EnqueueAsync(documentId, cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentIndexDataUpdated, "Document", documentId, document.Name,
            "Index data updated", cancellationToken: cancellationToken, offlineOrigin: origin);
        return new IndexDataOperationResult(documentId, document.Name, document.ConcurrencyToken);
    }

    /// <summary>Replaces ONE field's values while preserving every other field's current values (offline journal op).</summary>
    public async Task<IndexDataOperationResult> SetFieldAsync(
        Guid documentId,
        Guid fieldDefinitionId,
        IReadOnlyList<string> values,
        Guid? ifMatch,
        AuditOfflineOrigin? origin,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        var rows = await dbContext.FieldValues
            .Where(v => v.DocumentId == documentId)
            .OrderBy(v => v.Ordinal).ThenBy(v => v.Id)
            .Select(v => new { v.FieldDefinitionId, v.Value })
            .ToListAsync(cancellationToken);
        var groups = rows.GroupBy(r => r.FieldDefinitionId)
            .Select(g => new DocumentMetadataController.SetFieldValueGroup
            {
                FieldDefinitionId = g.Key,
                Values = [.. g.Select(x => x.Value)],
            })
            .ToList();
        var existing = groups.FirstOrDefault(g => g.FieldDefinitionId == fieldDefinitionId);
        if (existing is null)
        {
            groups.Add(new DocumentMetadataController.SetFieldValueGroup
            {
                FieldDefinitionId = fieldDefinitionId,
                Values = [.. values],
            });
        }
        else
        {
            existing.Values = [.. values];
        }

        return await ReplaceAsync(documentId, groups, confirmDuplicateClaims: false, ifMatch, origin, cancellationToken);
    }
}
