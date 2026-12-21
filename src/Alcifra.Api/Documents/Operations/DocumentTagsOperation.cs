using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Concurrency;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

/// <summary>The document, its resulting normalized tags and the new document ETag token after a tag change.</summary>
public sealed record TagSetOperationResult(Guid DocumentId, string DocumentName, List<string> Tags, Guid Etag);

/// <summary>
/// The shared document-tag write (ADR 1230 slice 3): whole-set replacement for the online endpoint and per-tag
/// add/remove for offline write-back, all through <see cref="TagSetWriter"/> and the document verb contract.
/// </summary>
public sealed class DocumentTagsOperation(
    AlcifraDbContext dbContext,
    TagSetWriter tags,
    DocumentAccessService access,
    DocumentVerbs documents,
    IDocumentIndexQueue queue,
    IAuditRecorder audit)
{
    public async Task<TagSetOperationResult> SetAsync(
        Guid documentId, IReadOnlyList<string>? requestedTags, Guid? ifMatch, AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        var document = await LoadEditableAsync(documentId, cancellationToken);
        return await ApplyAsync(document, requestedTags, ifMatch, origin, cancellationToken);
    }

    public async Task<TagSetOperationResult> AddAsync(
        Guid documentId, string tag, AuditOfflineOrigin? origin, CancellationToken cancellationToken, Guid? ifMatch = null)
    {
        var document = await LoadEditableAsync(documentId, cancellationToken);
        var current = await CurrentAsync(documentId, cancellationToken);
        var normalized = TagSetWriter.Normalize(tag);
        if (normalized.Length == 0 || current.Contains(normalized, StringComparer.Ordinal))
        {
            return new TagSetOperationResult(documentId, document.Name, current, document.ConcurrencyToken);
        }

        return await ApplyAsync(document, [.. current, normalized], ifMatch, origin, cancellationToken);
    }

    public async Task<TagSetOperationResult> RemoveAsync(
        Guid documentId, string tag, AuditOfflineOrigin? origin, CancellationToken cancellationToken, Guid? ifMatch = null)
    {
        var document = await LoadEditableAsync(documentId, cancellationToken);
        var current = await CurrentAsync(documentId, cancellationToken);
        var normalized = TagSetWriter.Normalize(tag);
        if (normalized.Length == 0 || !current.Contains(normalized, StringComparer.Ordinal))
        {
            return new TagSetOperationResult(documentId, document.Name, current, document.ConcurrencyToken);
        }

        return await ApplyAsync(document, [.. current.Where(t => !string.Equals(t, normalized, StringComparison.Ordinal))],
            ifMatch, origin, cancellationToken);
    }

    private async Task<Domain.Documents.Document> LoadEditableAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var document = await dbContext.Documents.SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();
        if (!await access.CanEditIndexDataAsync(documentId, cancellationToken))
        {
            throw new DocumentAccessDeniedException("edit tags on");
        }

        return document;
    }

    private async Task<List<string>> CurrentAsync(Guid documentId, CancellationToken cancellationToken) =>
        await dbContext.DocumentTags.Where(t => t.DocumentId == documentId)
            .OrderBy(t => t.Tag).Select(t => t.Tag).ToListAsync(cancellationToken);

    private async Task<TagSetOperationResult> ApplyAsync(
        Domain.Documents.Document document, IReadOnlyList<string>? requestedTags, Guid? ifMatch, AuditOfflineOrigin? origin,
        CancellationToken cancellationToken)
    {
        List<string> normalized = null!;
        await documents.MutateAsync(
            ifMatch,
            document,
            apply: async () => normalized = await tags.ApplyAsync(document, requestedTags, cancellationToken),
            afterCommit: () => queue.EnqueueAsync(document.Id, cancellationToken),
            cancellationToken: cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentTagsUpdated, "Document", document.Id, document.Name,
            normalized.Count == 0 ? "Tags cleared" : $"Tags: {string.Join(", ", normalized)}",
            cancellationToken: cancellationToken, offlineOrigin: origin);
        return new TagSetOperationResult(document.Id, document.Name, normalized, document.ConcurrencyToken);
    }
}
