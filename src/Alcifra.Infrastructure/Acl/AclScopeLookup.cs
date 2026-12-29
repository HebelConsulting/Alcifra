using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Acl;

/// <summary>
/// The governing ACL scope of a document (the nearest ancestor or itself with BreaksInheritance, else the root),
/// resolved through the request-scoped document facts and memoised per document (#2988).
/// </summary>
/// <remarks>
/// One batched fact query per tree LEVEL rather than per document, and a document whose parent's scope is already
/// known resolves from that alone. Deliberately not a recursive CTE: the model stays provider-agnostic across
/// PostgreSQL and SQLite.
/// </remarks>
public static class AclScopeLookup
{
    private static string Key(AlcifraDbContext db, Guid documentId) =>
        LookupKeys.Scoped(db, "acl-scope", documentId.ToString("N"));

    public static async Task<Guid> ResolveAsync(
        AlcifraDbContext db, Guid documentId, CancellationToken cancellationToken = default) =>
        (await ResolveManyAsync(db, [documentId], cancellationToken))[documentId];

    /// <summary>
    /// The scope already resolved in this request, if any — for a caller that carries it across a
    /// <c>SaveChanges</c> (which clears the request cache) for a document whose ancestry did not change.
    /// </summary>
    public static bool TryGetCached(AlcifraDbContext db, Guid documentId, out Guid scope) =>
        db.LookupCache.TryGet<Guid>(Key(db, documentId), out scope);

    /// <summary>
    /// Records a governing scope a caller already resolved before its save, so the row built after the save
    /// does not walk the ancestor chain again. Only for a document whose ancestry/inheritance did not change.
    /// </summary>
    public static void Prime(AlcifraDbContext db, Guid documentId, Guid scope) =>
        db.LookupCache.Set(Key(db, documentId), scope);

    public static async Task<Dictionary<Guid, Guid>> ResolveManyAsync(
        AlcifraDbContext db, IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<Guid, Guid>();
        var missing = new List<Guid>();
        foreach (var id in documentIds.Distinct())
        {
            if (db.LookupCache.TryGet<Guid>(Key(db, id), out var cached))
            {
                result[id] = cached;
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count == 0)
        {
            return result;
        }

        var resolved = new Dictionary<Guid, Guid>();
        var walking = missing.ToDictionary(id => id, id => id);
        while (walking.Count > 0)
        {
            var level = walking.Values.Distinct().ToList();
            var facts = await DocumentLookup.GetManyAsync(db, level, cancellationToken);
            var next = new Dictionary<Guid, Guid>();
            foreach (var (original, currentId) in walking)
            {
                if (!facts.TryGetValue(currentId, out var fact))
                {
                    throw new InvalidOperationException(
                        $"Document {currentId} was not found while resolving the governing ACL scope of {original}.");
                }

                if (fact.BreaksInheritance || fact.ParentId is not { } parentId)
                {
                    resolved[original] = currentId;
                }
                else if (db.LookupCache.TryGet<Guid>(Key(db, parentId), out var parentScope))
                {
                    resolved[original] = parentScope;
                }
                else
                {
                    next[original] = parentId;
                }
            }

            walking = next;
        }

        foreach (var (id, scope) in resolved)
        {
            db.LookupCache.Set(Key(db, id), scope);
            result[id] = scope;
        }

        return result;
    }
}
