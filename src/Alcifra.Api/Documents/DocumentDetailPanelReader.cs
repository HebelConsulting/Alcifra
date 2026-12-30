using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>
/// Everything the detail pane reads beside the document resource itself — mask, index data, tags,
/// subscription and versions — in ONE response when the client asks
/// <c>GET /api/documents/{id}?include=panel</c>. Additive: without the query the document resource is
/// unchanged, and an older server or an offline archive without the panel keeps the client's per-rel path.
/// </summary>
public sealed class DocumentDetailPanelResource
{
    public DocumentMetadataController.MaskAssignmentResource? Mask { get; set; }

    public DocumentMetadataController.IndexDataResource? IndexData { get; set; }

    public List<string> Tags { get; set; } = [];

    public bool Subscribed { get; set; }

    public DocumentVersionsController.DocumentVersionListResource? Versions { get; set; }
}

public sealed class DocumentDetailPanelReader(
    AlcifraDbContext dbContext,
    DocumentMetadataReader metadata,
    DocumentVersionListReader versions,
    ICurrentUserAccessor currentUserAccessor)
{
    public async Task<DocumentDetailPanelResource> ReadAsync(
        Guid documentId, Guid? maskVersionId, IUrlHelper url, CancellationToken cancellationToken)
    {
        // A scoped DbContext is not thread-safe, so the sub-reads run in sequence inside this one request —
        // the round trips saved are the client's five HTTP requests, each with its own auth and ACL work.
        var maskRead = await metadata.ReadMaskAsync(documentId, maskVersionId, cancellationToken);
        var indexRead = await metadata.ReadIndexDataAsync(documentId, cancellationToken);
        var tags = await dbContext.DocumentTags
            .Where(t => t.DocumentId == documentId)
            .OrderBy(t => t.Tag)
            .Select(t => t.Tag)
            .ToListAsync(cancellationToken);

        var subscribed = currentUserAccessor.UserId is { } userId
            && await dbContext.DocumentSubscriptions.AnyAsync(
                s => s.DocumentId == documentId && s.UserId == userId, cancellationToken);

        var versionRead = await versions.ReadAsync(documentId, url, cursor: null, limit: null, cancellationToken);

        return new DocumentDetailPanelResource
        {
            Mask = maskRead.Resource,
            IndexData = indexRead.Resource,
            Tags = tags,
            Subscribed = subscribed,
            Versions = versionRead.Resource,
        };
    }
}
