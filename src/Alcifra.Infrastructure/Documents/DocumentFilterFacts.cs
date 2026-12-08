using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Documents;

/// <summary>
/// The document-level facts the shared filter tests (#2633), loaded once per export walk: mask name, sensitivity
/// label, workflow state, and the document's index-field values by field NAME. Dates and authors are per version and
/// stay in <see cref="DocumentFilterMatcher"/>.
/// </summary>
public sealed class DocumentFilterFacts
{
    private readonly Dictionary<Guid, DocumentFilterMatcher.Facts> _byDocument;

    private DocumentFilterFacts(Dictionary<Guid, DocumentFilterMatcher.Facts> byDocument) => _byDocument = byDocument;

    public DocumentFilterMatcher.Facts? For(Document document) => _byDocument.GetValueOrDefault(document.Id);

    public static async Task<DocumentFilterFacts> LoadAsync(
        AlcifraDbContext dbContext, IReadOnlyCollection<Document> documents, CancellationToken cancellationToken)
    {
        var documentIds = documents.Select(d => d.Id).ToList();

        var maskVersionIds = documents.Select(d => d.MaskVersionId).OfType<Guid>().Distinct().ToList();
        var maskNameByVersion = await dbContext.MaskVersions
            .Where(v => maskVersionIds.Contains(v.Id))
            .Select(v => new { v.Id, v.Name })
            .ToDictionaryAsync(v => v.Id, v => v.Name, cancellationToken);

        var labelIds = documents.Select(d => d.SensitivityLabelId).OfType<Guid>().Distinct().ToList();
        var labelById = await dbContext.SensitivityLabelDefinitions
            .Where(l => labelIds.Contains(l.Id))
            .Select(l => new { l.Id, l.Name, l.Rank })
            .ToDictionaryAsync(l => l.Id, cancellationToken);

        // A document's CURRENT state: the workflow row of the version it shows — never a guess across versions.
        var currentVersionIds = documents.Select(d => d.CurrentVersionId).OfType<Guid>().Distinct().ToList();
        var stateByVersion = await dbContext.WorkflowStates
            .Where(w => currentVersionIds.Contains(w.DocumentVersionId))
            .Select(w => new { w.DocumentVersionId, w.Status })
            .ToDictionaryAsync(w => w.DocumentVersionId, w => w.Status, cancellationToken);

        var values = await dbContext.FieldValues
            .Where(v => documentIds.Contains(v.DocumentId))
            .Select(v => new { v.DocumentId, v.FieldDefinitionId, v.Value })
            .ToListAsync(cancellationToken);
        var definitionIds = values.Select(v => v.FieldDefinitionId).Distinct().ToList();
        var fieldNameById = await dbContext.FieldDefinitions
            .Where(f => definitionIds.Contains(f.Id))
            .Select(f => new { f.Id, f.Name })
            .ToDictionaryAsync(f => f.Id, f => f.Name, cancellationToken);

        var valuesByDocument = values
            .Where(v => fieldNameById.ContainsKey(v.FieldDefinitionId))
            .GroupBy(v => v.DocumentId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyDictionary<string, IReadOnlyList<string>>)g
                    .GroupBy(v => fieldNameById[v.FieldDefinitionId])
                    .ToDictionary(field => field.Key, field => (IReadOnlyList<string>)[.. field.Select(v => v.Value)]));

        // The CONFIRMED-version count — the listing row's own rule (DocumentSummaryQueries), so `versionCount` means
        // the number the Versions dialog shows. One grouped query however many documents (ADR 0557).
        var confirmedVersionsByDocument = (await dbContext.DocumentVersions
                .Where(v => documentIds.Contains(v.DocumentId) && v.Status == DocumentVersionStatus.Confirmed)
                .GroupBy(v => v.DocumentId)
                .Select(g => new { DocumentId = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken))
            .ToDictionary(g => g.DocumentId, g => g.Count);

        var byDocument = documents.ToDictionary(
            d => d.Id,
            d =>
            {
                var state = d.CurrentVersionId is { } current && stateByVersion.TryGetValue(current, out var status)
                    ? status.ToString()
                    : null;
                var label = d.SensitivityLabelId is { } labelId && labelById.TryGetValue(labelId, out var definition)
                    ? definition
                    : null;
                return new DocumentFilterMatcher.Facts(
                    Document: d,
                    MaskName: d.MaskVersionId is { } mv && maskNameByVersion.TryGetValue(mv, out var maskName) ? maskName : string.Empty,
                    SensitivityLabelName: label?.Name,
                    SensitivityRank: label?.Rank,
                    VersionCount: confirmedVersionsByDocument.GetValueOrDefault(d.Id),
                    WorkflowStateName: state,
                    IndexValues: valuesByDocument.GetValueOrDefault(d.Id) ?? new Dictionary<string, IReadOnlyList<string>>());
            });

        return new DocumentFilterFacts(byDocument);
    }
}
