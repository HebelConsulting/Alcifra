using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Masks;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// The mask facts a document detail and the SaveChanges invariants need, read from the identity row rather than
/// its current version. Name and RepresentsPrincipalField joined so one cached lookup answers every caller in a
/// save (#3003 follow-up: classify-save issued seven lookups of two mask versions, plus bookable/principal ones).
/// </summary>
public sealed record MaskFacts(
    Guid? MaskId, bool IsFolderMask, bool IsBookable, string? Name = null, string? RepresentsPrincipalField = null,
    Guid? DefaultSensitivityLabelId = null);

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
        if (maskVersionId == Guid.Empty)
        {
            return null;
        }

        if (db.LookupCache.TryGet<Entry>(Key(db, maskVersionId), out var cached))
        {
            return cached.Facts;
        }

        // The change tracker is what this save is ABOUT to write — a mask version or mask added or edited in the
        // same SaveChanges is not visible to a query. Prefer the tracked entities where both exist; a tracked
        // version whose mask is untracked still asks the database for the mask's flags.
        var trackedVersion = db.ChangeTracker.Entries<MaskVersion>()
            .FirstOrDefault(e => e.Entity.Id == maskVersionId)?.Entity;
        if (trackedVersion is not null)
        {
            var trackedMask = db.ChangeTracker.Entries<Mask>()
                .FirstOrDefault(e => e.Entity.TenantId == trackedVersion.TenantId && e.Entity.Id == trackedVersion.MaskId)?.Entity;
            if (trackedMask is not null)
            {
                var tracked = new MaskFacts(
                    trackedVersion.MaskId, trackedMask.IsFolderMask, trackedMask.IsBookable,
                    trackedVersion.Name, trackedMask.RepresentsPrincipalField, trackedVersion.DefaultSensitivityLabelId);
                db.LookupCache.Set(Key(db, maskVersionId), new Entry(tracked));
                return tracked;
            }

            // The version is tracked but its mask is not (a caller edited a mask version, or a test seeded one
            // in this context): the version's own row may not be persisted yet, so ask only the Masks table.
            var maskFlags = await db.Masks
                .IgnoreQueryFilters(["TenantFilter"])
                .Where(m => m.TenantId == trackedVersion.TenantId && m.Id == trackedVersion.MaskId)
                .Select(m => new { m.IsFolderMask, m.IsBookable, m.RepresentsPrincipalField })
                .FirstOrDefaultAsync(cancellationToken);
            var trackedFacts = maskFlags is null
                ? null
                : new MaskFacts(
                    trackedVersion.MaskId, maskFlags.IsFolderMask, maskFlags.IsBookable,
                    trackedVersion.Name, maskFlags.RepresentsPrincipalField, trackedVersion.DefaultSensitivityLabelId);
            db.LookupCache.Set(Key(db, maskVersionId), new Entry(trackedFacts));
            return trackedFacts;
        }

        // Mask identity facts are tenant-wide metadata: cached across requests when the versioned metadata
        // cache is wired (ADR 1273). Pending metadata changes bypass it so a SaveChanges invariant sees the
        // state the save is about to write.
        if (db.MetadataCache is { } cache && db.CurrentTenantId is { } tenantId && !db.HasPendingMetadataChanges)
        {
            var fromCache = await cache.GetOrLoadAsync(
                tenantId, "mask-version", maskVersionId.ToString("N"),
                loadToken => LoadFactsAsync(db, maskVersionId, loadToken), cancellationToken);
            db.LookupCache.Set(Key(db, maskVersionId), new Entry(fromCache));
            return fromCache;
        }

        var facts = await LoadFactsAsync(db, maskVersionId, cancellationToken);
        db.LookupCache.Set(Key(db, maskVersionId), new Entry(facts));
        return facts;
    }

    private static async Task<MaskFacts?> LoadFactsAsync(
        AlcifraDbContext db, Guid maskVersionId, CancellationToken cancellationToken)
    {
        var row = await db.MaskVersions
            .IgnoreQueryFilters(["TenantFilter"])
            .Where(v => v.Id == maskVersionId)
            .Join(
                db.Masks.IgnoreQueryFilters(["TenantFilter"]),
                v => new { v.TenantId, Id = v.MaskId },
                m => new { m.TenantId, m.Id },
                (v, m) => new
                {
                    v.TenantId,
                    v.MaskId,
                    v.Name,
                    v.DefaultSensitivityLabelId,
                    m.IsFolderMask,
                    m.IsBookable,
                    m.RepresentsPrincipalField,
                })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        // A Mask tracked in this save wins over the queried row: the save is about to write its new flags.
        var trackedMaskForRow = db.ChangeTracker.Entries<Mask>()
            .FirstOrDefault(e => e.Entity.TenantId == row.TenantId && e.Entity.Id == row.MaskId)?.Entity;
        return new MaskFacts(
            row.MaskId,
            trackedMaskForRow?.IsFolderMask ?? row.IsFolderMask,
            trackedMaskForRow?.IsBookable ?? row.IsBookable,
            row.Name,
            trackedMaskForRow?.RepresentsPrincipalField ?? row.RepresentsPrincipalField,
            row.DefaultSensitivityLabelId);
    }
}
