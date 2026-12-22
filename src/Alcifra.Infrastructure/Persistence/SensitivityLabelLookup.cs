using Microsoft.EntityFrameworkCore;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>One tenant's sensitivity label metadata, read once per request.</summary>
public sealed record SensitivityLabelFacts(Guid Id, string Name, string? Color, int Rank);

/// <summary>
/// Per-request memo of the current tenant's <see cref="SensitivityLabelDefinition"/> set, so clearance checks
/// and listings read the label table once instead of once per document (#2988).
/// </summary>
public static class SensitivityLabelLookup
{
    private static string Key(AlcifraDbContext db) => LookupKeys.Scoped(db, "labels", "all");

    public static Task<IReadOnlyList<SensitivityLabelFacts>> GetAllAsync(
        AlcifraDbContext db, CancellationToken cancellationToken = default) =>
        db.LookupCache.GetOrAddAsync(
            Key(db),
            async token =>
            {
                var rows = await db.SensitivityLabelDefinitions
                    .Select(l => new { l.Id, l.Name, l.Color, l.Rank })
                    .ToListAsync(token);
                return (IReadOnlyList<SensitivityLabelFacts>)[.. rows
                    .Select(l => new SensitivityLabelFacts(l.Id, l.Name, l.Color, l.Rank))];
            },
            cancellationToken);
}
