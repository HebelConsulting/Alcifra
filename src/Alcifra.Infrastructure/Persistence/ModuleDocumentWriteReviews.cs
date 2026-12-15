using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>The pre-save review step of <c>AlcifraDbContext.SaveChanges(Async)</c> (ABI 2.8, ADR 1179).</summary>
internal static class ModuleDocumentWriteReviews
{
    internal static async Task ReviewAsync(
        AlcifraDbContext db, IModuleDocumentWriteReviewer? reviewer, CancellationToken cancellationToken)
    {
        if (reviewer is null || reviewer.ReviewedMasks.Count == 0)
        {
            return;
        }

        var writes = await ModuleDocumentWriteCollector.CollectAsync(db, reviewer.ReviewedMasks, cancellationToken);
        if (writes.Count > 0)
        {
            await reviewer.ReviewAsync(writes, cancellationToken);
        }
    }

    internal static void Review(AlcifraDbContext db, IModuleDocumentWriteReviewer? reviewer) =>
        ReviewAsync(db, reviewer, CancellationToken.None).GetAwaiter().GetResult();
}
