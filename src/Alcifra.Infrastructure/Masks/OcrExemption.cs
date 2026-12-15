using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Masks;

/// <summary>The masks whose documents are never OCR-converted (ADR 1180), and the lookups the OCR paths share.</summary>
public static class OcrExemption
{
    /// <summary>True when <paramref name="maskId"/> is one of the OCR-exempt well-known masks.</summary>
    public static bool IsExempt(Guid? maskId) => maskId is { } id && WellKnownMaskIds.OcrExemptMasks.Contains(id);

    /// <summary>Whether the document wears an OCR-exempt mask. False when the document is missing — a caller only
    /// exempts what it can see.</summary>
    public static async Task<bool> IsExemptAsync(AlcifraDbContext db, Guid documentId, CancellationToken cancellationToken)
    {
        var maskId = await db.Documents
            .Where(d => d.Id == documentId)
            .Select(d => db.MaskVersions.Where(v => v.Id == d.MaskVersionId).Select(v => (Guid?)v.MaskId).FirstOrDefault())
            .FirstOrDefaultAsync(cancellationToken);
        return IsExempt(maskId);
    }

    /// <summary>The subset of <paramref name="documentIds"/> that wear an OCR-exempt mask, in one query.</summary>
    public static async Task<HashSet<Guid>> ExemptDocumentIdsAsync(
        AlcifraDbContext db, IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0)
        {
            return [];
        }

        var masks = WellKnownMaskIds.OcrExemptMasks.ToList();
        var ids = await (
                from document in db.Documents
                where documentIds.Contains(document.Id)
                join version in db.MaskVersions on document.MaskVersionId equals version.Id
                where masks.Contains(version.MaskId)
                select document.Id)
            .ToListAsync(cancellationToken);
        return [.. ids];
    }
}
