using Microsoft.EntityFrameworkCore;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>The mask facts a document detail needs, read from the identity row rather than its current version.</summary>
public sealed record MaskFacts(Guid? MaskId, bool IsFolderMask, bool IsBookable);

/// <summary>
/// Per-request memo of the mask identity facts for a mask version, shared through
/// <see cref="AlcifraDbContext.LookupCache"/>. Kept in Infrastructure so controllers do not query the
/// Mask set directly (the concurrency guards scan controller source for DbSet names).
/// </summary>
public static class MaskLookup
{
    private sealed record Entry(MaskFacts? Facts);

    private static string Key(AlcifraDbContext db, Guid maskVersionId) =>
        LookupKeys.Scoped(db, "mask-version", maskVersionId.ToString("N"));

    public static async Task<MaskFacts?> GetForVersionAsync(
        AlcifraDbContext db, Guid maskVersionId, CancellationToken cancellationToken = default)
    {
        if (db.LookupCache.TryGet<Entry>(Key(db, maskVersionId), out var cached))
        {
            return cached.Facts;
        }

        var row = await db.MaskVersions
            .Where(v => v.Id == maskVersionId)
            .Join(
                db.Masks,
                v => new { v.TenantId, Id = v.MaskId },
                m => new { m.TenantId, m.Id },
                (v, m) => new { v.MaskId, m.IsFolderMask, m.IsBookable })
            .SingleOrDefaultAsync(cancellationToken);
        var facts = row is null ? null : new MaskFacts(row.MaskId, row.IsFolderMask, row.IsBookable);
        db.LookupCache.Set(Key(db, maskVersionId), new Entry(facts));
        return facts;
    }
}
