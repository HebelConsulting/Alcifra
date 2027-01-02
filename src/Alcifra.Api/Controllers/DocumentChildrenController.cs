using System.Linq.Expressions;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Ocr;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.Checkout;
using Alcifra.Api.Errors.Exceptions.LegalHolds;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.Pagination;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The document's relationship listings and child creation: children (list/create) and referencing-folders.
/// Split out of DocumentsController (#466); routes unchanged — ListChildren/CreateChild check rights against
/// the parent document itself, since that is the container being read/written (ADR 0209).
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}")]
[Authorize]
public partial class DocumentChildrenController : ControllerBase
{
    private readonly AlcifraDbContext _dbContext;
    private readonly Documents.DocumentAccessService _access;
    private readonly Documents.IClearanceScopeResolver _clearanceScope;
    private readonly ICurrentTenantAccessor _currentTenantAccessor;

    // Shared with the SaveChanges invariant, so what this offers and what that permits are the same answer
    // rather than two that agree today (#673, ADR 0655).
    private readonly IMaskContainmentProvider _containment;

    private readonly DocumentChildCreationOperation _childCreation;

    private readonly DocumentSummaryRowBuilder _summaryRows;

    public DocumentChildrenController(
        AlcifraDbContext dbContext,
        Documents.DocumentAccessService access,
        Documents.IClearanceScopeResolver clearanceScope,
        ICurrentTenantAccessor currentTenantAccessor,
        IMaskContainmentProvider containment,
        DocumentChildCreationOperation childCreation,
        DocumentSummaryRowBuilder summaryRows)
    {
        _summaryRows = summaryRows;
        _dbContext = dbContext;
        _access = access;
        _clearanceScope = clearanceScope;
        _currentTenantAccessor = currentTenantAccessor;
        _containment = containment;
        _childCreation = childCreation;
    }


    /// <summary>The listed folder itself — its sort order, what the `create-child` rel needs to decide, and the
    /// facts the permission lookups share.</summary>
    private record FolderRow(
        FolderContentsSortOrder ContentsSortOrder, Guid? MaskId, bool IsPersonalRoot, Guid? ParentId,
        bool BreaksInheritance, Guid? PersonalRootOwnerId, Guid? SensitivityLabelId, Guid MaskVersionId);


    public class DocumentChildrenResource : HypermediaResource
    {
        public List<DocumentSummaryResource> Children { get; set; } = [];

        // The listed folder's persisted default contents sort order (ADR "Per-folder contents sort order"). The
        // clients apply it (folders-first) as the default order when the folder is opened; a column-header click
        // is an ephemeral override. Serialized as the int enum value (Name=0/DocumentDate=1/Created=2).
        public FolderContentsSortOrder ContentsSortOrder { get; set; }

        /// <summary>May the caller create a plain child in the folder this collection belongs to? (#854)</summary>
        /// <remarks>
        /// The collection's own `create-child` rel, converted: it pointed at this very collection's address and
        /// differed from `self` only by method (ADR 0719). The reason it exists at all is the one its removed
        /// comment gave — a caller that reached a folder through its collection rather than through its
        /// parent's listing must get the SAME answer to "can I create here?" as the row would give (ADR 0637).
        /// </remarks>
        public bool CanCreateChildren { get; set; }
    }

    // "children", not "documents" — /documents/{id}/documents would repeat the same word despite being
    // nominally consistent with /repositories/{id}/documents (a Repository -> documents relationship is
    // container-to-item, while Document -> children is item-to-item, so the two were never perfectly
    // parallel anyway). See ADR "Nested Document creation".
    // Cursor-based pagination (?cursor=&limit=) — see ADR "Pagination for list endpoints". Sorted
    // CreatedAt ascending, Id ascending as tiebreaker.
    [HttpGet("children")]
    public async Task<IActionResult> ListChildren(Guid documentId, [FromQuery] string? cursor, [FromQuery] int? limit,
        [FromQuery] bool? foldersOnly, [FromQuery] string? sort, [FromQuery] string? order,
        [FromQuery] string? name, [FromQuery] string? type, [FromQuery] string? tags, [FromQuery] string? owner,
        [FromQuery] string? scope,
        CancellationToken cancellationToken)
    {
        // The export picker (#3155): a CanExport caller may drill every active repository regardless of ACLs,
        // because CanExport is the tenant-wide gate the export itself enforces.
        var exportScope = string.Equals(scope, "export", StringComparison.OrdinalIgnoreCase);
        if (exportScope && !await _access.HasExportRightAsync(cancellationToken))
        {
            return Forbid();
        }

        // Fetch the listed folder's persisted contents sort order (ADR "Per-folder contents sort order") — also
        // serves as the existence check (null = no such document).
        // Also reads what the `create-child` rel below needs — the folder's own mask, and whether it is a
        // personal root. In this query rather than a second one: it already reads this row, and the rel is
        // about THIS folder, not about the children.
        var folder = await _dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => new FolderRow(
                d.ContentsSortOrder,
                _dbContext.MaskVersions.Where(mv => mv.Id == d.MaskVersionId).Select(mv => (Guid?)mv.MaskId).FirstOrDefault(),
                d.PersonalOfUserId != null,
                d.ParentId,
                d.BreaksInheritance,
                d.PersonalRootOwnerId,
                d.SensitivityLabelId,
                d.MaskVersionId))
            .FirstOrDefaultAsync(cancellationToken);
        if (folder is null)
        {
            return NotFound();
        }

        DocumentLookup.Prime(
            _dbContext,
            new DocumentFacts(
                documentId, folder.ParentId, folder.BreaksInheritance, folder.PersonalRootOwnerId,
                folder.SensitivityLabelId, folder.MaskVersionId));

        var folderSortOrder = folder.ContentsSortOrder;

        if (!exportScope && !await _access.CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        var pageSize = PageSize.Resolve(limit);
        var rules = await _containment.ForAsync(_dbContext, _currentTenantAccessor.TenantId!.Value, cancellationToken);

        // Clearance enforcement (ADR "Sensitivity clearance enforcement"): drop children labelled above the
        // caller's clearance so they're hidden from listings entirely. No-op unless the tenant enforces it.
        // The export picker lists the whole tenant tree: export is already the broader gate (#3155).
        var query = _dbContext.Documents.Where(d => d.ParentId == documentId);
        if (!exportScope)
        {
            var clearance = await _clearanceScope.ResolveAsync(cancellationToken);
            query = clearance.Filter(query);
        }

        var nameFilter = CleanFilter(name);
        var typeFilter = CleanFilter(type);
        var tagsFilter = CleanFilter(tags);
        var ownerFilter = CleanFilter(owner);
        var (childSort, descending, explicitSort) = ParseSort(sort, order, (int)folderSortOrder);
        var hasFilters = nameFilter is not null || typeFilter is not null || tagsFilter is not null || ownerFilter is not null;
        var pagedBySort = explicitSort || hasFilters;

        if (nameFilter is { } nameTerm)
        {
            var lowered = nameTerm.ToLower();
            query = query.Where(d => d.Name.ToLower().Contains(lowered));
        }

        if (tagsFilter is { } tagTerm)
        {
            var lowered = tagTerm.ToLower();
            query = query.Where(d => _dbContext.DocumentTags.Any(t => t.DocumentId == d.Id && t.Tag.ToLower().Contains(lowered)));
        }

        if (foldersOnly == true)
        {
            // The tree shows folders only (#2907): drop documents in SQL before the walk.
            var folderMasks = rules.FolderMaskIds.ToList();
            query = query.Where(d => _dbContext.MaskVersions.Any(mv => mv.Id == d.MaskVersionId && folderMasks.Contains(mv.MaskId))
                || (!_dbContext.MaskVersions.Any(mv => mv.Id == d.MaskVersionId)
                    && !_dbContext.DocumentVersions.Any(v => v.DocumentId == d.Id)));
        }

        // Per-row visibility (ADR 0765): a child the caller cannot SEE is not listed — a name is data too,
        // and WebDAV has filtered this way since its hardening, so listing what the mount hides was a
        // standing ADR 0509 parity violation. Pagination is walk-and-collect (the repositories listing's
        // shape): fetch batches, drop invisible rows, until the page fills and one more visible row proves
        // hasMore. The rights batch is the SAME one the capability flags need, so the filter costs no extra
        // queries — the flags are stamped from it below instead of re-resolving.
        // HasChildren/HasVersions (and the other derived columns) are computed in batched queries over the
        // page's ids — never stored. See ADR 1236 and DocumentSummaryQueries.
        var page = new List<DocumentSummaryRow>(pageSize);
        var rightsByRow = new Dictionary<Guid, Application.Abstractions.EffectiveRights>(pageSize);
        var hasMore = false;
        string? nextCursor = null;

        if (pagedBySort)
        {
            // Sorted / filtered listing (#2907): the ordering and the filters live in the document query (so EF
            // translates them to SQL and only the page's rows are projected), and an offset cursor follows the
            // DISPLAYED order.
            var folderMasks = rules.FolderMaskIds.ToList();
            Expression<Func<Document, bool>> isFolder = d =>
                _dbContext.MaskVersions.Any(mv => mv.Id == d.MaskVersionId && folderMasks.Contains(mv.MaskId))
                || (!_dbContext.MaskVersions.Any(mv => mv.Id == d.MaskVersionId)
                    && !_dbContext.DocumentVersions.Any(v => v.DocumentId == d.Id));
            Expression<Func<Document, string>> maskName = d =>
                _dbContext.MaskVersions.Where(mv => mv.Id == d.MaskVersionId).Select(mv => mv.Name).FirstOrDefault() ?? string.Empty;
            Expression<Func<Document, string>> ownerName = d =>
                _dbContext.Users
                    .Where(u => u.Id == ((d.CurrentVersionId != null
                        ? _dbContext.DocumentVersions.Where(v => v.Id == d.CurrentVersionId && v.DocumentId == d.Id).Select(v => (Guid?)v.CreatedByUserId).FirstOrDefault()
                        : _dbContext.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Status == DocumentVersionStatus.Confirmed).OrderByDescending(v => v.VersionNumber).Select(v => (Guid?)v.CreatedByUserId).FirstOrDefault())
                        ?? d.CreatedByUserId))
                    .Select(u => u.DisplayName).FirstOrDefault() ?? string.Empty;
            Expression<Func<Document, DateOnly>> documentDate = d =>
                (d.CurrentVersionId != null
                    ? _dbContext.DocumentVersions.Where(v => v.Id == d.CurrentVersionId && v.DocumentId == d.Id).Select(v => (DateOnly?)v.DocumentDate).FirstOrDefault()
                    : _dbContext.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Status == DocumentVersionStatus.Confirmed).OrderByDescending(v => v.VersionNumber).Select(v => (DateOnly?)v.DocumentDate).FirstOrDefault())
                ?? DateOnly.MinValue;
            Expression<Func<Document, TimeOnly>> documentTime = d =>
                (d.CurrentVersionId != null
                    ? _dbContext.DocumentVersions.Where(v => v.Id == d.CurrentVersionId && v.DocumentId == d.Id).Select(v => (TimeOnly?)v.DocumentTime).FirstOrDefault()
                    : _dbContext.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Status == DocumentVersionStatus.Confirmed).OrderByDescending(v => v.VersionNumber).Select(v => (TimeOnly?)v.DocumentTime).FirstOrDefault())
                ?? TimeOnly.MinValue;
            Expression<Func<Document, long>> sizeBytes = d =>
                (d.CurrentVersionId != null
                    ? _dbContext.DocumentVersions.Where(v => v.Id == d.CurrentVersionId && v.DocumentId == d.Id).Select(v => (long?)v.SizeBytes).FirstOrDefault()
                    : _dbContext.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Status == DocumentVersionStatus.Confirmed).OrderByDescending(v => v.VersionNumber).Select(v => (long?)v.SizeBytes).FirstOrDefault())
                ?? -1;
            Expression<Func<Document, DateTimeOffset>> filedAt = d =>
                (d.CurrentVersionId != null
                    ? _dbContext.DocumentVersions.Where(v => v.Id == d.CurrentVersionId && v.DocumentId == d.Id).Select(v => (DateTimeOffset?)v.CreatedAt).FirstOrDefault()
                    : _dbContext.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Status == DocumentVersionStatus.Confirmed).OrderByDescending(v => v.VersionNumber).Select(v => (DateTimeOffset?)v.CreatedAt).FirstOrDefault())
                ?? DateTimeOffset.MinValue;
            Expression<Func<Document, string>> firstTag = d =>
                _dbContext.DocumentTags.Where(t => t.DocumentId == d.Id).OrderBy(t => t.Tag).Select(t => t.Tag).FirstOrDefault() ?? string.Empty;

            if (typeFilter is { } typeTerm)
            {
                var lowered = typeTerm.ToLower();
                query = query.Where(d => (_dbContext.MaskVersions.Where(mv => mv.Id == d.MaskVersionId).Select(mv => mv.Name).FirstOrDefault() ?? string.Empty).ToLower().Contains(lowered));
            }

            if (ownerFilter is { } ownerTerm)
            {
                var lowered = ownerTerm.ToLower();
                query = query.Where(d => (_dbContext.Users
                    .Where(u => u.Id == ((d.CurrentVersionId != null
                        ? _dbContext.DocumentVersions.Where(v => v.Id == d.CurrentVersionId && v.DocumentId == d.Id).Select(v => (Guid?)v.CreatedByUserId).FirstOrDefault()
                        : _dbContext.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Status == DocumentVersionStatus.Confirmed).OrderByDescending(v => v.VersionNumber).Select(v => (Guid?)v.CreatedByUserId).FirstOrDefault())
                        ?? d.CreatedByUserId))
                    .Select(u => u.DisplayName).FirstOrDefault() ?? string.Empty).ToLower().Contains(lowered));
            }

            var ordered = query.OrderByDescending(isFolder);
            IOrderedQueryable<Document> sorted = childSort switch
            {
                ChildSort.Name => descending
                    ? ordered.ThenByDescending(d => d.Name.ToLower()).ThenBy(d => d.Name).ThenBy(d => d.Id)
                    : ordered.ThenBy(d => d.Name.ToLower()).ThenBy(d => d.Name).ThenBy(d => d.Id),
                ChildSort.Type => descending
                    ? ordered.ThenByDescending(maskName).ThenBy(d => d.Name).ThenBy(d => d.Id)
                    : ordered.ThenBy(maskName).ThenBy(d => d.Name).ThenBy(d => d.Id),
                ChildSort.DocumentDate => descending
                    ? ordered.ThenByDescending(documentDate).ThenByDescending(documentTime).ThenBy(d => d.Name).ThenBy(d => d.Id)
                    : ordered.ThenBy(documentDate).ThenBy(documentTime).ThenBy(d => d.Name).ThenBy(d => d.Id),
                ChildSort.Size => descending
                    ? ordered.ThenByDescending(sizeBytes).ThenBy(d => d.Name).ThenBy(d => d.Id)
                    : ordered.ThenBy(sizeBytes).ThenBy(d => d.Name).ThenBy(d => d.Id),
                ChildSort.Owner => descending
                    ? ordered.ThenByDescending(ownerName).ThenBy(d => d.Name).ThenBy(d => d.Id)
                    : ordered.ThenBy(ownerName).ThenBy(d => d.Name).ThenBy(d => d.Id),
                ChildSort.Tags => descending
                    ? ordered.ThenByDescending(firstTag).ThenBy(d => d.Name).ThenBy(d => d.Id)
                    : ordered.ThenBy(firstTag).ThenBy(d => d.Name).ThenBy(d => d.Id),
                _ => descending
                    ? ordered.ThenByDescending(filedAt).ThenBy(d => d.Name).ThenBy(d => d.Id)
                    : ordered.ThenBy(filedAt).ThenBy(d => d.Name).ThenBy(d => d.Id),
            };

            var rawOffset = int.TryParse(cursor, out var parsedOffset) && parsedOffset >= 0 ? parsedOffset : 0;
            while (true)
            {
                var baseRows = await DocumentSummaryQueries.BaseRows(
                        _dbContext, sorted.Skip(rawOffset).Take(pageSize + 1))
                    .ToListAsync(cancellationToken);
                var batch = await DocumentSummaryQueries.CompleteAsync(_dbContext, baseRows, cancellationToken);
                if (batch.Count == 0)
                {
                    break;
                }

                var batchStart = rawOffset;
                rawOffset += batch.Count;
                var batchRights = await _access.GetCallerRightsForManyAsync([.. batch.Select(b => b.Id)], cancellationToken);
                for (var i = 0; i < batch.Count; i++)
                {
                    var row = batch[i];
                    if (!batchRights.TryGetValue(row.Id, out var r) || (!exportScope && !r.CanSee))
                    {
                        continue;
                    }

                    if (page.Count == pageSize)
                    {
                        hasMore = true;
                        nextCursor = (batchStart + i).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    }

                    page.Add(row);
                    rightsByRow[row.Id] = r;
                }

                if (hasMore || batch.Count <= pageSize)
                {
                    break;
                }
            }
        }
        else
        {
            if (Cursor.TryDecode(cursor, out var cursorCreatedAt, out var cursorId))
            {
                query = query.Where(d => d.CreatedAt > cursorCreatedAt || (d.CreatedAt == cursorCreatedAt && d.Id > cursorId));
            }

            var scan = query;
            while (true)
            {
                var baseRows = await DocumentSummaryQueries.BaseRows(
                        _dbContext, scan.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(pageSize + 1))
                    .ToListAsync(cancellationToken);
                var batch = await DocumentSummaryQueries.CompleteAsync(_dbContext, baseRows, cancellationToken);
                if (batch.Count == 0)
                {
                    break;
                }

                var batchRights = await _access.GetCallerRightsForManyAsync([.. batch.Select(b => b.Id)], cancellationToken);
                foreach (var row in batch)
                {
                    if (!batchRights.TryGetValue(row.Id, out var r) || (!exportScope && !r.CanSee))
                    {
                        continue;
                    }

                    if (page.Count == pageSize)
                    {
                        hasMore = true;
                        break;
                    }

                    page.Add(row);
                    rightsByRow[row.Id] = r;
                }

                if (hasMore || batch.Count <= pageSize)
                {
                    break; // the page is proven full, or the folder is exhausted
                }

                var last = batch[^1];
                scan = query.Where(d => d.CreatedAt > last.CreatedAt || (d.CreatedAt == last.CreatedAt && d.Id > last.Id));
            }

            if (hasMore)
            {
                nextCursor = Cursor.Encode(page[^1].CreatedAt, page[^1].Id);
            }
        }

        string Href(string? at) => Url.Action(nameof(ListChildren), new
        {
            documentId,
            cursor = at,
            limit = pageSize,
            foldersOnly = foldersOnly == true ? true : (bool?)null,
            sort = CleanFilter(sort),
            order = CleanFilter(order),
            name = nameFilter,
            type = typeFilter,
            tags = tagsFilter,
            owner = ownerFilter,
            scope = exportScope ? "export" : null,
        })!;

        var links = new List<Link>
        {
            new("self", Href(cursor), "GET"),
        };

        // `create-child` was advertised here UNCONDITIONALLY, which is the same bug the row-level rel was added
        // to fix, one level up: it offered a create on a Notebook, on an ephemeral staging folder and on a
        // personal space's first level, all of which the server refuses (#634).
        //
        // It matters more than a stray link, because this rel and the row's are now ONE name. A caller that
        // reached the same folder through its collection rather than through its parent's listing would
        // otherwise get the opposite answer to the same question — which is precisely the drift that having one
        // rel for one create is meant to remove (ADR 0637).

        if (hasMore && nextCursor is not null)
        {
            links.Add(new Link("next", Href(nextCursor), "GET"));
        }

        var children = await _summaryRows.BuildAsync(page, rightsByRow, rules, cancellationToken);

        // The FOLDER's own rights, which the per-row batch above does not cover — it answers the children, and
        // this answers their parent. One document's worth of work on a read that already does several queries,
        // and the alternative (a client fetching the folder resource just to learn whether it may upload here)
        // is the per-rel round trip ADR 0557 exists to prevent.
        var folderRights = await _access.GetCallerRightsAsync(documentId, cancellationToken);

        return Ok(new DocumentChildrenResource
        {
            Children = children,
            ContentsSortOrder = folderSortOrder,
            CanCreateChildren = folderRights.CanCreateSubItems
                && ChildCreationPolicy.AdmitsPlainChild(folder.MaskId, folder.IsPersonalRoot),
            Links = links,
        });
    }

    private enum ChildSort
    {
        Created,
        Name,
        Type,
        DocumentDate,
        Size,
        Tags,
        Owner,
    }

    private static string? CleanFilter(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static (ChildSort Sort, bool Descending, bool ExplicitSort) ParseSort(string? sort, string? order, int folderContentsSortOrder)
    {
        var explicitSort = !string.IsNullOrWhiteSpace(sort);
        var parsed = (sort ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "stored" => folderContentsSortOrder switch
            {
                0 => ChildSort.Name,
                1 => ChildSort.DocumentDate,
                _ => ChildSort.Created,
            },
            "name" => ChildSort.Name,
            "type" => ChildSort.Type,
            "documentdate" or "date" => ChildSort.DocumentDate,
            "size" => ChildSort.Size,
            "tags" => ChildSort.Tags,
            "owner" => ChildSort.Owner,
            "created" => ChildSort.Created,
            _ => ChildSort.Created,
        };
        var descending = string.Equals(order?.Trim(), "desc", StringComparison.OrdinalIgnoreCase);
        return (parsed, descending, explicitSort);
    }

    // Batched tag lookup for a page of documents (ADR "List-row columns and sorting") — one query, grouped by
    // document, tags sorted; empty for a document with none.
    // Standing convention: every GET action gets a companion HEAD action — a separate action, not
    // relying on ASP.NET Core to strip GET's body automatically.
    [HttpHead("children")]
    public async Task<IActionResult> HeadChildren(Guid documentId, [FromQuery] string? scope, CancellationToken cancellationToken)
    {
        var exportScope = string.Equals(scope, "export", StringComparison.OrdinalIgnoreCase);
        if (exportScope && !await _access.HasExportRightAsync(cancellationToken))
        {
            return Forbid();
        }

        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        if (!exportScope && !await _access.CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        return NoContent();
    }


    // Plain mutable classes, not records — same XmlSerializer rationale as elsewhere.
    public class ReferencingFolderResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        // Full folder path, e.g. "Repositories / Contracts / 2026" — disambiguates same-named folders.
        public string Path { get; set; } = string.Empty;
    }

    // The document's real (primary) home folder — where it actually lives, as opposed to the folders that merely
    // reference it (ADR 0506). Null when the item is a repository root, or when the caller can't see the parent.
    public class PrimaryLocationResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string Path { get; set; } = string.Empty;
    }

    public class ReferencingFoldersResource : HypermediaResource
    {
        public PrimaryLocationResource? PrimaryLocation { get; set; }

        public List<ReferencingFolderResource> Folders { get; set; } = [];
    }

    private record ReferencingFolderRow(Guid ReferenceId, DateTimeOffset CreatedAt, Guid FolderId, string FolderName);

    // Lists every folder that holds a reference (shortcut) to this item — the inverse of
    // DocumentReferencesController's per-folder listing. See ADR "References-of-an-item list". Requires CanSee
    // on the item, and each referencing folder is filtered to those the caller can also see (so it can't leak
    // the existence of a folder the caller has no access to). Cursor-paginated over the DocumentReference row
    // (CreatedAt asc, Id asc), same per-item-filtered walk as RepositoriesController.List.
    [HttpGet("referencing-folders")]
    public async Task<IActionResult> ListReferencingFolders(Guid documentId, [FromQuery] string? cursor, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        if (!await _access.CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        // The document's real home (ADR 0506): its parent folder, shown as the prominent "Primary location" row.
        // Null when the item is a repository root (no parent) or when the caller can't see the parent — don't
        // leak a location the caller has no access to.
        var realParentId = await _dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => d.ParentId)
            .SingleAsync(cancellationToken);

        PrimaryLocationResource? primaryLocation = null;
        if (realParentId is { } parentId && await _access.CanSeeAsync(parentId, cancellationToken))
        {
            var parentName = await _dbContext.Documents
                .Where(d => d.Id == parentId)
                .Select(d => d.Name)
                .SingleAsync(cancellationToken);

            primaryLocation = new PrimaryLocationResource
            {
                Id = parentId,
                Name = parentName,
                Path = await _dbContext.BuildFolderPathAsync(parentId, cancellationToken),
                Links = [new Link("open", $"/api/documents/{parentId}", "GET")],
            };
        }

        var pageSize = PageSize.Resolve(limit);

        // The parent folder must still exist (the join to Documents applies the soft-delete filter).
        var query = _dbContext.DocumentReferences
            .Where(r => r.TargetDocumentId == documentId && _dbContext.Documents.Any(d => d.Id == r.ParentFolderId));

        if (Cursor.TryDecode(cursor, out var cursorCreatedAt, out var cursorId))
        {
            query = query.Where(r => r.CreatedAt > cursorCreatedAt || (r.CreatedAt == cursorCreatedAt && r.Id > cursorId));
        }

        var candidates = await query
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new ReferencingFolderRow(
                r.Id,
                r.CreatedAt,
                r.ParentFolderId,
                _dbContext.Documents.Where(d => d.Id == r.ParentFolderId).Select(d => d.Name).FirstOrDefault()!))
            .ToListAsync(cancellationToken);

        var visible = new List<ReferencingFolderResource>();
        DateTimeOffset? lastCreatedAt = null;
        Guid? lastId = null;
        var hasMore = false;

        foreach (var candidate in candidates)
        {
            if (visible.Count >= pageSize)
            {
                if (await _access.CanSeeAsync(candidate.FolderId, cancellationToken))
                {
                    hasMore = true;
                    break;
                }

                lastCreatedAt = candidate.CreatedAt;
                lastId = candidate.ReferenceId;
                continue;
            }

            if (await _access.CanSeeAsync(candidate.FolderId, cancellationToken))
            {
                visible.Add(new ReferencingFolderResource
                {
                    Id = candidate.FolderId,
                    Name = candidate.FolderName,
                    Path = await _dbContext.BuildFolderPathAsync(candidate.FolderId, cancellationToken),
                    Links = [new Link("open", $"/api/documents/{candidate.FolderId}", "GET")],
                });
            }

            lastCreatedAt = candidate.CreatedAt;
            lastId = candidate.ReferenceId;
        }

        var links = new List<Link> { new("self", Url.Action(nameof(ListReferencingFolders), new { documentId, cursor, limit = pageSize })!, "GET") };

        if (hasMore && lastCreatedAt is { } created && lastId is { } id)
        {
            var nextCursor = Cursor.Encode(created, id);
            links.Add(new Link("next", Url.Action(nameof(ListReferencingFolders), new { documentId, cursor = nextCursor, limit = pageSize })!, "GET"));
        }

        return Ok(new ReferencingFoldersResource { PrimaryLocation = primaryLocation, Folders = visible, Links = links });
    }

    // Standing convention: every GET action gets a companion HEAD action.
    [HttpHead("referencing-folders")]
    public async Task<IActionResult> HeadReferencingFolders(Guid documentId, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        if (!await _access.CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        return NoContent();
    }
}
