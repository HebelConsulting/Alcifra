using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Modules;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// The one answer to "is this module ACTIVE for the ambient tenant" (ADRs 0737/0740) — asked by the
/// controller gate, the transitions surface and the root's rel emission. One helper rather than three
/// copies of the derived-active question, because the copies are exactly what would drift on the grace
/// arithmetic.
/// </summary>
public static class ModuleActivationCheck
{
    private static string ActivationsKey(AlcifraDbContext db) =>
        LookupKeys.Scoped(db, "module-activations", "all");

    private static Task<Dictionary<string, ModuleActivation>> ActivationsAsync(
        AlcifraDbContext dbContext, CancellationToken cancellationToken) =>
        dbContext.LookupCache.GetOrAddAsync(
            ActivationsKey(dbContext),
            async token =>
            {
                var rows = await dbContext.ModuleActivations
                    .AsNoTracking()
                    .Select(a => new { a.ModuleId, a.SupportContractEndDate })
                    .ToListAsync(token);
                return rows
                    .GroupBy(a => a.ModuleId, StringComparer.Ordinal)
                    .ToDictionary(
                        g => g.Key,
                        g => new ModuleActivation
                        {
                            ModuleId = g.Key,
                            SupportContractEndDate = g.First().SupportContractEndDate,
                        },
                        StringComparer.Ordinal);
            },
            cancellationToken);

    /// <summary>True when the ambient tenant holds an activation whose derived state is active.</summary>
    public static async Task<bool> IsActiveAsync(
        AlcifraDbContext dbContext, string moduleId, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await ActivationsAsync(dbContext, cancellationToken)).TryGetValue(moduleId, out var activation)
        && ModuleActivationPolicy.IsActive(activation, now);

    /// <summary>
    /// Which of <paramref name="moduleIds"/> are active for the ambient tenant — the same question as
    /// <see cref="IsActiveAsync"/>, asked once for several modules instead of once per module.
    /// </summary>
    /// <remarks>
    /// Here rather than at the call sites for this file's stated reason: the derived-active arithmetic
    /// (including the grace window) must have ONE implementation, and a caller that needs the set rather
    /// than a single answer would otherwise write the loop itself. Two already had.
    /// </remarks>
    public static async Task<HashSet<string>> ActiveIdsAsync(
        AlcifraDbContext dbContext,
        IReadOnlyCollection<string> moduleIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (moduleIds.Count == 0)
        {
            return [];
        }

        var activations = await ActivationsAsync(dbContext, cancellationToken);
        return moduleIds
            .Where(id => activations.TryGetValue(id, out var activation) && ModuleActivationPolicy.IsActive(activation, now))
            .ToHashSet(StringComparer.Ordinal);
    }
}
