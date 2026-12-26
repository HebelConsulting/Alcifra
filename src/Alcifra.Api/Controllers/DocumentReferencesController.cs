using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.References;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.Pagination;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

using Alcifra.Api.Documents;
using Alcifra.Api.Documents.Operations;
using Alcifra.Infrastructure.Masks;

namespace Alcifra.Api.Controllers;

/// <summary>
/// See ADR "Desktop drag-and-drop move and reference". A reference is a shortcut that files
/// an existing document/folder into another folder without changing its real home (Document.ParentId). This
/// controller lists/creates/removes references filed in a folder. References are exposed on their own list
/// endpoint (not merged into /children), so the existing children listing/pagination/resource shape is
/// untouched — the desktop loads children + references and shows both. GET/HEAD require CanSee on the
/// folder; POST requires CanCreateSubItems on the folder + CanSee on the target; DELETE requires
/// CanCreateSubItems on the folder. Removing a reference removes only the shortcut, never the target.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{folderId:guid}/references")]
[Authorize]
public class DocumentReferencesController : ControllerBase
{
    private readonly AlcifraDbContext _dbContext;
    private readonly ICurrentTenantAccessor _currentTenantAccessor;
    private readonly IMaskContainmentProvider _containment;
    private readonly DocumentReferenceOperation _referenceOperation;

    public DocumentReferencesController(
        AlcifraDbContext dbContext,
        ICurrentTenantAccessor currentTenantAccessor,
        IMaskContainmentProvider containment,
        IAuditRecorder audit,
        Documents.DocumentAccessService access,
        ICurrentUserAccessor currentUser,
        IUserSystemRightsResolver userSystemRights,
        DocumentReferenceOperation referenceOperation)
    {
        _dbContext = dbContext;
        _currentTenantAccessor = currentTenantAccessor;
        _containment = containment;
        _audit = audit;
        _access = access;
        _currentUser = currentUser;
        _userSystemRights = userSystemRights;
        _referenceOperation = referenceOperation;
    }

    private readonly Documents.DocumentAccessService _access;
    private readonly IAuditRecorder _audit;
    private readonly ICurrentUserAccessor _currentUser;
    private readonly IUserSystemRightsResolver _userSystemRights;

    // Plain mutable classes, not records — XmlSerializer (ADR "JSON/XML content negotiation") needs a
    // parameterless constructor and settable properties.
    public class ReferenceResource : HypermediaResource
    {
        public Guid ReferenceId { get; set; }

        // The referenced item (target). Named Id (not TargetId) so a reference row and a child document row
        // read the same way client-side.
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        /// <summary>The target's stable personal kind, when it is a provisioned personal-space item (ADR 1266, #2012).</summary>
        public string? PersonalKind { get; set; }

        public bool HasChildren { get; set; }

        public bool HasVersions { get; set; }

        // The TARGET is a folder by its mask, not by "has no file" (#1708; FolderRows).
        public bool IsFolder { get; set; }

        public bool HasSubfolders { get; set; }

        // True when at least one other DocumentReference targets this item — see ADR "References-of-an-item
        // list". Lets a reference row offer "References …" on its target too.
        public bool HasReferences { get; set; }

        // The target's real home folder (Document.ParentId) — null if the target is a repository root. Drives
        // the client's "Go to …" navigation.
        public Guid? RealParentId { get; set; }

        // Always true — lets the client render the shortcut icon and reference-specific context menu without
        // inferring it from the endpoint.
        public bool IsReference { get; set; } = true;

        // The TARGET's list-row columns, exactly as a child row carries them (#768). A reference is another
        // appearance of a document, so its row is the same row — these were absent, and the contents list drew
        // blank Type / Doc date / Size / Tags cells for every referenced item while its columns worked
        // perfectly for children.
        public string FileExtension { get; set; } = string.Empty;

        public string DocumentType { get; set; } = string.Empty;

        public DateOnly? DocumentDate { get; set; }

        public TimeOnly? DocumentTime { get; set; }

        public long? SizeBytes { get; set; }

        public List<string> Tags { get; set; } = [];

        public string SensitivityLabelName { get; set; } = string.Empty;

        public string? SensitivityLabelColor { get; set; }

        public int VersionCount { get; set; }

        public DateTimeOffset? VersionCreatedAt { get; set; }

        public string? Icon { get; set; }

        /// <inheritdoc cref="DocumentChildrenController.DocumentSummaryResource.CreatedBy"/>
        public string CreatedBy { get; set; } = string.Empty;
    }

    public class ReferenceListResource : HypermediaResource
    {
        public List<ReferenceResource> References { get; set; } = [];
    }

    public class CreateReferenceRequest
    {
        public Guid TargetId { get; set; }
    }

    // Cursor-based pagination (?cursor=&limit=) — see ADR "Pagination for list endpoints". Sorted CreatedAt
    // ascending, Id ascending as tiebreaker. A reference whose target is soft-deleted is excluded (the join
    // to Documents applies the soft-delete query filter), and reappears when the target is restored.
    [HttpGet]
    public async Task<IActionResult> List(Guid folderId, [FromQuery] string? cursor, [FromQuery] int? limit,
        [FromQuery] bool? foldersOnly, CancellationToken cancellationToken)
    {
        var folder = await _dbContext.Documents
            .Where(d => d.Id == folderId)
            .Select(d => new
            {
                d.MaskVersionId,
                d.ParentId,
                d.BreaksInheritance,
                d.PersonalRootOwnerId,
                d.SensitivityLabelId,
                MaskId = _dbContext.MaskVersions.Where(mv => mv.Id == d.MaskVersionId).Select(mv => (Guid?)mv.MaskId).FirstOrDefault(),
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (folder is null)
        {
            return NotFound();
        }

        DocumentLookup.Prime(
            _dbContext,
            new DocumentFacts(
                folderId, folder.ParentId, folder.BreaksInheritance, folder.PersonalRootOwnerId,
                folder.SensitivityLabelId, folder.MaskVersionId));

        if (!await CanSeeAsync(folderId, cancellationToken))
        {
            return Forbid();
        }

        var pageSize = PageSize.Resolve(limit);
        var rules = await _containment.ForAsync(_dbContext, _currentTenantAccessor.TenantId!.Value, cancellationToken);

        var query = _dbContext.DocumentReferences
            .Where(r => r.ParentFolderId == folderId && _dbContext.Documents.Any(d => d.Id == r.TargetDocumentId));

        if (foldersOnly == true)
        {
            // The tree shows folders only (#2907): a reference whose target is a folder by its mask, not by "no
            // version" (FolderRows), dropped in SQL before the walk so document targets cost nothing.
            var folderMasks = rules.FolderMaskIds.ToList();
            query = query.Where(r => _dbContext.Documents.Any(d => d.Id == r.TargetDocumentId
                && (_dbContext.MaskVersions.Any(mv => mv.Id == d.MaskVersionId && folderMasks.Contains(mv.MaskId))
                    || (!_dbContext.MaskVersions.Any(mv => mv.Id == d.MaskVersionId)
                        && !_dbContext.DocumentVersions.Any(v => v.DocumentId == d.Id)))));
        }

        if (Cursor.TryDecode(cursor, out var cursorCreatedAt, out var cursorId))
        {
            query = query.Where(r => r.CreatedAt > cursorCreatedAt || (r.CreatedAt == cursorCreatedAt && r.Id > cursorId));
        }

        // The presentation booleans are computed against the TARGET (a reference to a folder shows the
        // folder icon and drills into the folder's children), mirroring DocumentsController.ListChildren.
        //
        // Per-row visibility (ADR 0765): a reference whose TARGET the caller cannot see is not listed — the
        // row's display name IS the target's name, the same leak one level removed. Walk-and-collect, like
        // the children listing: batches, drop invisible, until the page fills and one extra proves hasMore.
        var page = new List<ReferencePageRow>(pageSize);
        var hasMore = false;
        var scan = query;
        while (true)
        {
            var batch = await DocumentSummaryQueries.ReferencePageAsync(_dbContext, scan, pageSize + 1, cancellationToken);
            if (batch.Count == 0)
            {
                break;
            }

            DocumentSummaryQueries.PrimeFacts(_dbContext, batch.Select(b => b.BaseRow));
            var targetRights = await _access.GetCallerRightsForManyAsync([.. batch.Select(b => b.TargetId)], cancellationToken);
            foreach (var row in batch)
            {
                if (!targetRights.TryGetValue(row.TargetId, out var r) || !r.CanSee)
                {
                    continue;
                }

                if (page.Count == pageSize)
                {
                    hasMore = true;
                    break;
                }

                page.Add(row);
            }

            if (hasMore || batch.Count <= pageSize)
            {
                break;
            }

            var last = batch[^1];
            scan = query.Where(r => r.CreatedAt > last.CreatedAt || (r.CreatedAt == last.CreatedAt && r.Id > last.ReferenceId));
        }

        var links = new List<Link> { new("self", Url.Action(nameof(List), new { folderId, cursor, limit = pageSize, foldersOnly })!, "GET") };

        if (hasMore)
        {
            var nextCursor = Cursor.Encode(page[^1].CreatedAt, page[^1].ReferenceId);
            links.Add(new Link("next", Url.Action(nameof(List), new { folderId, cursor = nextCursor, limit = pageSize, foldersOnly })!, "GET"));
        }

        // The TARGETS' list-row columns, from the SAME projection a child row uses (#768). The base columns came
        // with the reference batch; CompleteAsync adds the version/fact columns in two queries (#2988).
        var columns = (await DocumentSummaryQueries.CompleteAsync(
                _dbContext, [.. page.Select(p => p.BaseRow)], cancellationToken))
            .ToDictionary(r => r.Id);

        var references = page
            .Select(row => BuildResource(folderId, row.ReferenceId, row.BaseRow, columns.GetValueOrDefault(row.TargetId), rules))
            .ToList();

        // The Users folder (ADR 1066) is where an administrator reaches other people's spaces: its rows are where
        // `take-over` lives, and listing it is the audited act the retired admin listing used to be — access to
        // private spaces is not silent (ADR 0377), wherever the list is read from.
        if (folder.MaskId == WellKnownMaskIds.Users)
        {
            await UsersFolderListing.AdvertiseTakeOverAsync(references, _dbContext, _currentUser, _userSystemRights, cancellationToken);
            await _audit.RecordAsync(
                AuditActions.AdminViewedPersonalSpaces,
                details: $"Listed {references.Count} personal {(references.Count == 1 ? "space" : "spaces")}.",
                cancellationToken: cancellationToken);
        }

        return Ok(new ReferenceListResource { References = references, Links = links });
    }

    // Standing convention: every GET action gets a companion HEAD action.
    [HttpHead]
    public async Task<IActionResult> HeadList(Guid folderId, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == folderId, cancellationToken))
        {
            return NotFound();
        }

        if (!await CanSeeAsync(folderId, cancellationToken))
        {
            return Forbid();
        }

        return NoContent();
    }

    [HttpPost]
    public async Task<IActionResult> Create(Guid folderId, [FromBody] CreateReferenceRequest request, CancellationToken cancellationToken)
    {
        var result = await _referenceOperation.CreateAsync(folderId, request.TargetId,
            proposedId: null, origin: null, cancellationToken);
        var reference = result.Reference;
        var targetBaseRows = await DocumentSummaryQueries.BaseRows(
                _dbContext, _dbContext.Documents.Where(d => d.Id == request.TargetId))
            .ToListAsync(cancellationToken);
        var target = targetBaseRows.Single();

        var created = (await DocumentSummaryQueries.CompleteAsync(_dbContext, targetBaseRows, cancellationToken))
            .Single();

        return CreatedAtAction(nameof(List), new { folderId }, BuildResource(
            folderId,
            reference.Id,
            target,
            created,
            await _containment.ForAsync(_dbContext, _currentTenantAccessor.TenantId!.Value, cancellationToken)));
    }

    // Removes only the shortcut, never the target. Requires CanCreateSubItems on the containing folder (the
    // right that governs that folder's contents).
    [HttpDelete("{referenceId:guid}")]
    public async Task<IActionResult> Delete(Guid folderId, Guid referenceId, CancellationToken cancellationToken)
    {
        await _referenceOperation.DeleteAsync(folderId, referenceId, origin: null, cancellationToken);
        return NoContent();
    }

    private static ReferenceResource BuildResource(
        Guid folderId, Guid referenceId, DocumentBaseRow row, DocumentSummaryRow? columns, MaskContainmentRules rules)
    {
        // A reference row stands for a REAL document, so it advertises the same unconditional target
        // sub-resources a children row does (issue #416) — without them, a client that selects a reference has
        // the target's address but none of its collections, and either special-cases the row (a fetch per rel)
        // or quietly offers it less than the real row beside it. The row's own affordances (`delete`, `go-to`)
        // ride alongside. Conditional rels stay off for the children-listing's stated reason: a listing is the
        // wrong place to answer "may I?".
        var links = new List<Link>
        {
            new("delete", $"/api/documents/{folderId}/references/{referenceId}", "DELETE"),
            new("self", $"/api/documents/{row.Id}", "GET"),
            new("chat", $"/api/documents/{row.Id}/chat", "GET"),
            new("versions", $"/api/documents/{row.Id}/versions", "GET"),
            new("children", $"/api/documents/{row.Id}/children", "GET"),
            new("mask", $"/api/documents/{row.Id}/mask", "GET"),
            new("index-data", $"/api/documents/{row.Id}/index-data", "GET"),
            new("references", $"/api/documents/{row.Id}/references", "GET"),
            new("referencing-folders", $"/api/documents/{row.Id}/referencing-folders", "GET"),
        };

        if (row.ParentId is { } realParentId)
        {
            links.Add(new Link("go-to", $"/api/documents/{realParentId}", "GET"));
        }

        return new ReferenceResource
        {
            ReferenceId = referenceId,
            Id = row.Id,
            Name = row.Name,
            PersonalKind = columns?.PersonalKind,
            HasChildren = columns?.HasChildren ?? false,
            HasVersions = columns?.HasVersions ?? false,
            IsFolder = rules.IsFolderRow(columns?.MaskId, columns?.HasVersions ?? false),
            HasSubfolders = columns?.HasSubfolders ?? false,
            HasReferences = columns?.HasReferences ?? false,
            RealParentId = row.ParentId,
            IsReference = true,

            // The target's columns. Absent only if the target vanished between the two queries, in which case
            // the row keeps its defaults rather than failing the whole listing.
            FileExtension = Path.GetExtension(columns?.LatestObjectKey ?? string.Empty),
            DocumentType = columns?.DocumentType ?? string.Empty,
            DocumentDate = columns?.DocumentDate,
            DocumentTime = columns?.DocumentTime,
            SizeBytes = columns?.SizeBytes,
            Tags = columns?.Tags ?? [],
            SensitivityLabelName = columns?.SensitivityLabelName ?? string.Empty,
            SensitivityLabelColor = columns?.SensitivityLabelColor,
            VersionCount = columns?.VersionCount ?? 0,
            VersionCreatedAt = columns?.VersionCreatedAt,
            Icon = columns is null ? null : rules.IconOf(columns.MaskId),
            CreatedBy = columns?.CreatedByName ?? string.Empty,
            Links = links,
        };
    }

    // Walks up from startId via ParentId; true if candidateAncestorId is startId itself or any of its
    // ancestors. Rejects referencing an item into itself or its own subtree.
    private async Task<bool> IsAncestorOrSelfAsync(Guid candidateAncestorId, Guid startId, CancellationToken cancellationToken)
    {
        Guid? currentId = startId;

        while (currentId is { } id)
        {
            if (id == candidateAncestorId)
            {
                return true;
            }

            currentId = await _dbContext.Documents
                .Where(d => d.Id == id)
                .Select(d => d.ParentId)
                .SingleAsync(cancellationToken);
        }

        return false;
    }

    // Checks ServiceAccount first, then a logged-in User — the two accessors are mutually exclusive per
    // request. See ADR "Document-scope authorization retrofit for User".
    private Task<EffectiveRights> GetCallerRightsAsync(Guid documentId, CancellationToken cancellationToken) =>
        _access.GetCallerRightsAsync(documentId, cancellationToken);

    private async Task<bool> CanSeeAsync(Guid documentId, CancellationToken cancellationToken)
    {
        return (await GetCallerRightsAsync(documentId, cancellationToken)).CanSee;
    }

    private (Guid? UserId, Guid? ServiceAccountId) GetCallerIdentity() => _access.GetCallerIdentity();
}
