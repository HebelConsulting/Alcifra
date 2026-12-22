using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>The few tenant facts a request repeats: status, clearance enforcement and the external-links switch.</summary>
public sealed record TenantFacts(Guid Id, TenantStatus Status, bool EnforceClearance, bool AllowExternalLinks);

/// <summary>
/// Per-request memo of <see cref="TenantFacts"/> by tenant id, shared through <see cref="AlcifraDbContext.LookupCache"/>.
/// </summary>
public static class TenantLookup
{
    private sealed record Entry(TenantFacts? Facts);

    private static string Key(Guid tenantId) => $"tenant:{tenantId:N}";

    /// <summary>The tenant's facts, or null when no such tenant exists.</summary>
    public static async Task<TenantFacts?> GetAsync(
        AlcifraDbContext db, Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (db.LookupCache.TryGet<Entry>(Key(tenantId), out var cached))
        {
            return cached.Facts;
        }

        var row = await db.Tenants
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Id, t.Status, t.EnforceClearance, t.AllowExternalLinks })
            .SingleOrDefaultAsync(cancellationToken);

        var facts = row is null
            ? null
            : new TenantFacts(row.Id, row.Status, row.EnforceClearance, row.AllowExternalLinks);
        db.LookupCache.Set(Key(tenantId), new Entry(facts));
        return facts;
    }

    /// <summary>Records facts already loaded by a joined query (principal lookup) so later calls need no query.</summary>
    public static void Prime(AlcifraDbContext db, TenantFacts facts) =>
        db.LookupCache.Set(Key(facts.Id), new Entry(facts));
}
