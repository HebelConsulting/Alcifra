using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Documents;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Infrastructure.Search;

// Metadata-only search fallback (ADR "Metadata search (first slice)", 0249) — used when OpenSearch isn't
// configured. A case-insensitive query against existing Postgres data (Document.Name + FieldValue.Value +
// DocumentAnnotation.Text, ADR 0526);
// nothing new is stored. Ordered by Name (a stable, provider-agnostic order — no relevance, unlike the
// OpenSearch implementation). Tenant scope + soft-delete exclusion come from the DbContext query filters.
public class MetadataSearchService : ISearchService
{
    private readonly AlcifraDbContext _dbContext;

    public MetadataSearchService(AlcifraDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    // The fallback has no indexed ACL — the controller post-filters its hits by CanSee (ADR 0249).
    public bool PreFiltersByAcl => false;

    // The flat typed/system filters are an OpenSearch capability this fallback still ignores (ADR "Typed field filters
    // in search", "System-field search"); the SHARED DOCUMENT FILTER (#2674) it does honour — the same tree the
    // archive doors take, evaluated by the SAME matcher (Alcifra.Infrastructure.Documents.DocumentFilterMatcher), so
    // the two doors cannot disagree about what a filter means.
    public async Task<SearchPage> SearchAsync(
        string query, Guid? repositoryId, SearchAccess access, SearchFilters filters,
        int skip, int take, CancellationToken cancellationToken)
    {
        var term = query.Trim().ToLowerInvariant();
        if (term.Length == 0)
        {
            return new SearchPage([], false);
        }

        var documents = _dbContext.Documents.AsQueryable();

        if (repositoryId is { } rootId)
        {
            var descendantIds = await CollectSubtreeIdsAsync(rootId, cancellationToken);
            documents = documents.Where(d => descendantIds.Contains(d.Id));
        }

        var matched = documents.Where(d =>
            d.Name.ToLower().Contains(term)
            || _dbContext.FieldValues.Any(fv => fv.DocumentId == d.Id && fv.Value.ToLower().Contains(term))
            || _dbContext.DocumentAnnotations.Any(a => a.DocumentId == d.Id && a.Text.ToLower().Contains(term)));

        if (!string.IsNullOrEmpty(filters.FilterText))
        {
            return await FilteredAsync(matched, filters.FilterText, skip, take, cancellationToken);
        }

        var rows = await matched
            .OrderBy(d => d.Name).ThenBy(d => d.Id)
            .Skip(skip)
            .Take(take + 1)
            .Select(d => new
            {
                d.Id,
                d.Name,
                d.ParentId,
                // A folder by its mask, never by "has no file" (#1708): a file-less record is a document.
                IsFolder = _dbContext.MaskVersions.Where(mv => mv.Id == d.MaskVersionId)
                    .Select(mv => _dbContext.Masks.Where(m => m.Id == mv.MaskId).Select(m => m.IsFolderMask).FirstOrDefault())
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > take;
        var hits = rows.Take(take).Select(d => new SearchCandidate(d.Id, d.Name, d.IsFolder, d.ParentId)).ToList();
        return new SearchPage(hits, hasMore);
    }

    // The shared filter over the degraded engine: candidates come from the query term FIRST (so the fact loading is
    // bounded by what the term matched, not the archive), then the SAME matcher the export walks with decides — the
    // one way this engine can honour the tree without re-expressing its date, glob and label semantics in SQL, where
    // they would drift from the matcher's within a release. Paging happens over the survivors.
    private async Task<SearchPage> FilteredAsync(
        IQueryable<Document> matched, string filterText, int skip, int take, CancellationToken cancellationToken)
    {
        if (!DocumentFilterText.TryParse(filterText, out var tree, out _))
        {
            return new SearchPage([], false);   // validated at the door; an unreadable text matches nothing
        }

        var candidates = await matched.OrderBy(d => d.Name).ThenBy(d => d.Id).ToListAsync(cancellationToken);
        if (candidates.Count == 0)
        {
            return new SearchPage([], false);
        }

        var facts = await DocumentFilterFacts.LoadAsync(_dbContext, candidates, cancellationToken);
        var versions = new Dictionary<Guid, DocumentVersion>();
        foreach (var candidate in candidates)
        {
            if (await CurrentVersion.ResolveAsync(_dbContext.DocumentVersions, candidate.Id, candidate.CurrentVersionId, cancellationToken) is { } version)
            {
                versions[candidate.Id] = version;
            }
        }

        var userIds = candidates.Select(d => d.CreatedByUserId)
            .Concat(versions.Values.Select(v => v.CreatedByUserId)).OfType<Guid>().Distinct().ToList();
        var serviceAccountIds = candidates.Select(d => d.CreatedByServiceAccountId)
            .Concat(versions.Values.Select(v => v.CreatedByServiceAccountId)).OfType<Guid>().Distinct().ToList();
        var userNames = await _dbContext.Users.Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
        var serviceAccountNames = await _dbContext.ServiceAccounts.Where(s => serviceAccountIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name }).ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);

        IReadOnlyList<string> CreatorNames(Guid? userId, Guid? serviceAccountId) =>
        [
            .. userId is { } u && userNames.TryGetValue(u, out var userName) ? [userName] : Array.Empty<string>(),
            .. serviceAccountId is { } s && serviceAccountNames.TryGetValue(s, out var accountName) ? [accountName] : Array.Empty<string>(),
        ];

        var survivors = candidates
            .Where(d => facts.For(d) is { } documentFacts && versions.TryGetValue(d.Id, out var version)
                && DocumentFilterMatcher.Matches(tree, documentFacts, version, CreatorNames))
            .ToList();

        var page = survivors.Skip(skip).Take(take).ToList();
        var maskVersionIds = page.Select(d => d.MaskVersionId).OfType<Guid>().Distinct().ToList();
        var folderByVersion = await _dbContext.MaskVersions
            .Where(v => maskVersionIds.Contains(v.Id))
            .Select(v => new
            {
                v.Id,
                IsFolder = _dbContext.Masks.Where(m => m.Id == v.MaskId).Select(m => m.IsFolderMask).FirstOrDefault(),
            })
            .ToDictionaryAsync(v => v.Id, v => v.IsFolder, cancellationToken);

        var hits = page
            .Select(d => new SearchCandidate(d.Id, d.Name,
                d.MaskVersionId is { } maskVersionId && folderByVersion.GetValueOrDefault(maskVersionId), d.ParentId))
            .ToList();
        return new SearchPage(hits, survivors.Count > skip + take);
    }

    private async Task<HashSet<Guid>> CollectSubtreeIdsAsync(Guid rootId, CancellationToken cancellationToken)
    {
        var all = new HashSet<Guid> { rootId };
        var frontier = new List<Guid> { rootId };

        while (frontier.Count > 0)
        {
            var children = await _dbContext.Documents
                .Where(d => d.ParentId != null && frontier.Contains(d.ParentId.Value))
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);

            frontier = children.Where(all.Add).ToList();
        }

        return all;
    }
}
