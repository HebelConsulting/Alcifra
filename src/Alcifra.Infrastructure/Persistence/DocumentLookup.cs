using Microsoft.EntityFrameworkCore;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>Request-scoped key helpers shared by the Infrastructure lookup memos (#2988).</summary>
internal static class LookupKeys
{
    public static string Tenant(AlcifraDbContext db) =>
        db.CurrentTenantId?.ToString("N") ?? "none";

    public static string Scoped(AlcifraDbContext db, string prefix, string key) =>
        $"{prefix}:{Tenant(db)}:{key}";
}

/// <summary>The document columns permission and navigation helpers need for a single id.</summary>
public sealed record DocumentFacts(
    Guid Id,
    Guid? ParentId,
    bool BreaksInheritance,
    Guid? PersonalRootOwnerId,
    Guid? SensitivityLabelId,
    Guid MaskVersionId);

/// <summary>
/// Per-request memo of <see cref="DocumentFacts"/> by document id, shared through
/// <see cref="AlcifraDbContext.LookupCache"/>. Batched lookups fetch every missing id in ONE query.
/// </summary>
public static class DocumentLookup
{
    private sealed record Entry(DocumentFacts? Facts);

    private static string Key(AlcifraDbContext db, Guid id) =>
        LookupKeys.Scoped(db, "doc", id.ToString("N"));

    /// <summary>Fetches facts for the ids not already memoised, in one query over the missing ids.</summary>
    public static async Task<IReadOnlyDictionary<Guid, DocumentFacts>> GetManyAsync(
        AlcifraDbContext db, IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        var distinct = documentIds.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return new Dictionary<Guid, DocumentFacts>();
        }

        var found = new Dictionary<Guid, DocumentFacts>(distinct.Count);
        var missing = new List<Guid>();
        foreach (var id in distinct)
        {
            if (db.LookupCache.TryGet<Entry>(Key(db, id), out var cached))
            {
                if (cached.Facts is { } facts)
                {
                    found[id] = facts;
                }
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count == 0)
        {
            return found;
        }

        var rows = await db.Documents
            .IgnoreQueryFilters(["SoftDeleteFilter"])
            .Where(d => missing.Contains(d.Id))
            .Select(d => new
            {
                d.Id,
                d.ParentId,
                d.BreaksInheritance,
                d.PersonalRootOwnerId,
                d.SensitivityLabelId,
                d.MaskVersionId,
            })
            .ToListAsync(cancellationToken);
        var byId = rows.ToDictionary(r => r.Id);

        foreach (var id in missing)
        {
            if (byId.TryGetValue(id, out var row))
            {
                var facts = new DocumentFacts(
                    row.Id, row.ParentId, row.BreaksInheritance, row.PersonalRootOwnerId,
                    row.SensitivityLabelId, row.MaskVersionId);
                db.LookupCache.Set(Key(db, id), new Entry(facts));
                found[id] = facts;
            }
            else
            {
                // Cache the absence too, so a rights check against a missing id does not re-query.
                db.LookupCache.Set(Key(db, id), new Entry(null));
            }
        }

        return found;
    }

    /// <summary>The facts for one document, or null when it is not visible in the current tenant.</summary>
    public static async Task<DocumentFacts?> GetAsync(
        AlcifraDbContext db, Guid documentId, CancellationToken cancellationToken = default) =>
        (await GetManyAsync(db, [documentId], cancellationToken)).GetValueOrDefault(documentId);

    /// <summary>Records facts a controller's richer row query already loaded, so lookups need no query.</summary>
    public static void Prime(AlcifraDbContext db, DocumentFacts facts) =>
        db.LookupCache.Set(Key(db, facts.Id), new Entry(facts));
}
