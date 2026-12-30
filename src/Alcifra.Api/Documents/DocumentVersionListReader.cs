using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.Pagination;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Workflow;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

public enum DocumentVersionListStatus
{
    NotFound,
    Forbidden,
    Ok,
}

public sealed record DocumentVersionListRead(
    DocumentVersionListStatus Status, DocumentVersionsController.DocumentVersionListResource? Resource);

/// <summary>
/// Reads a document's visible version page — the <c>GET /api/documents/{id}/versions</c> listing and the
/// embedded versions of the detail panel (<c>GET /api/documents/{id}?include=panel</c>) share this one body.
/// </summary>
public sealed class DocumentVersionListReader(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    ICurrentUserAccessor currentUserAccessor,
    StrictEnvelopeDelivery strictEnvelopes,
    DocumentVersionResourceBuilder versionResources)
{
    public async Task<DocumentVersionListRead> ReadAsync(
        Guid documentId, IUrlHelper url, string? cursor, int? limit, CancellationToken cancellationToken)
    {
        // Reads serve soft-deleted (recycle-bin) documents too (ADR "Recycle bin tab") — the detail pane's
        // preview needs a deleted item's versions; auth still applies, mutations keep the filter.
        var docInfo = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"])
            .Where(d => d.Id == documentId)
            .Select(d => new { d.CurrentVersionId })
            .SingleOrDefaultAsync(cancellationToken);
        if (docInfo is null)
        {
            return new DocumentVersionListRead(DocumentVersionListStatus.NotFound, null);
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanReadContent)
        {
            return new DocumentVersionListRead(DocumentVersionListStatus.Forbidden, null);
        }

        var pageSize = PageSize.Resolve(limit);
        var query = dbContext.DocumentVersions.Where(v => v.DocumentId == documentId);

        // Workflow status-gating (ADR "Workflow status-gating"): hide gated versions (in a workflow, not yet
        // Released) from a caller without CanEditContent, unless they're that version's assigned reviewer — so
        // the latest *visible* version becomes their effective "current" one. EF Core null semantics make
        // `AssignedToUserId != uid` true for a resolved (null-assignee) gated version, hiding those too; a
        // caller with no user id (ServiceAccount) is never a reviewer, so every gated version is hidden.
        if (!rights.CanEditContent)
        {
            var uid = currentUserAccessor.UserId;
            query = uid is { } reviewerId
                ? query.Where(v => !dbContext.WorkflowStates.Any(w => w.DocumentVersionId == v.Id && w.Status != WorkflowStatus.Released && w.AssignedToUserId != reviewerId))
                : query.Where(v => !dbContext.WorkflowStates.Any(w => w.DocumentVersionId == v.Id && w.Status != WorkflowStatus.Released));
        }

        // The caller-aware current version: the pinned version if set + visible, else the caller's latest visible
        // confirmed version (gating already applied to `query`) — issue #265.
        var current = await CurrentVersion.ResolveAsync(query, documentId, docInfo.CurrentVersionId, cancellationToken);

        if (Cursor.TryDecode(cursor, out var cursorCreatedAt, out var cursorId))
        {
            query = query.Where(v => v.CreatedAt > cursorCreatedAt || (v.CreatedAt == cursorCreatedAt && v.Id > cursorId));
        }

        var fetched = await query
            .OrderBy(v => v.CreatedAt).ThenBy(v => v.Id)
            .Take(pageSize + 1)
            .Select(v => new VersionRow(v.Id, v.DocumentId, v.Status, v.VersionNumber, v.ObjectKey, v.Sha256Hash, v.CreatedAt, v.DocumentDate, v.DocumentTime, v.CreatedByUserId, v.CreatedByServiceAccountId, v.OcrLanguages, v.Comment, v.SystemComment, v.OcrVerdict, v.IsSigned, SizeBytes: v.SizeBytes))
            .ToListAsync(cancellationToken);

        var (page, hasMore) = Cursor.Split(fetched, pageSize);

        var links = new List<Link>
        {
            new("self", url.Action(nameof(DocumentVersionsController.List), "DocumentVersions", new { documentId, cursor, limit = pageSize })!, "GET"),
        };

        // Comparing two of these versions — the client appends ?from=&to= to this advertised address.
        // WITHHELD where that endpoint refuses, exactly as `text-layout` is: a comparison IS both versions'
        // plain text (#1485, ADR 0861; ADRs 0857/0543). A sealed document has no served text at all: its words
        // are inside the envelope (ADR 0975), so the comparison would be two empty sides reported as "no
        // differences" — the worst available answer.
        if (!await strictEnvelopes.RefusesPlaintextDoorsAsync(cancellationToken)
            && !await versionResources.ServesContentAsEnvelopeAsync(documentId, cancellationToken))
        {
            links.Add(new Link("compare", $"/api/documents/{documentId}/versions/compare", "GET"));
        }

        if (hasMore)
        {
            var nextCursor = Cursor.Encode(page[^1].CreatedAt, page[^1].Id);
            links.Add(new Link("next", url.Action(nameof(DocumentVersionsController.List), "DocumentVersions", new { documentId, cursor = nextCursor, limit = pageSize })!, "GET"));
        }

        var documentName = await versionResources.DocumentNameAsync(documentId, cancellationToken);
        var versions = new List<DocumentVersionResource>(page.Count);
        foreach (var row in page)
        {
            versions.Add(await versionResources.BuildAsync(row, documentName, cancellationToken));
        }

        return new DocumentVersionListRead(DocumentVersionListStatus.Ok, new DocumentVersionsController.DocumentVersionListResource
        {
            Versions = versions,
            Links = links,
            CurrentVersionId = current?.Id,
            CurrentVersionNumber = current?.VersionNumber,
        });
    }
}
