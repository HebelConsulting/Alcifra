using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>The mask definitions an offline export carries, plus what each exported folder admits (ADR 1230, #532).</summary>
internal sealed record OfflineExportMasksResult(
    List<MaskVersion> MaskVersions,
    Dictionary<Guid, List<FieldDefinition>> FieldsByMaskVersion,
    List<OfflineCreateKindRow> CreateKinds);

/// <summary>
/// Step 7 of the exporter (split from <see cref="RepositoryExporter"/> to keep it one responsibility): the pinned
/// mask versions an included document wears, and — for an offline export — the current mask versions and field
/// definitions of every kind each included folder admits, so the copy can offer the same New form offline.
/// </summary>
internal static class OfflineExportMasks
{
    public static async Task<OfflineExportMasksResult> LoadAsync(
        AlcifraDbContext dbContext,
        IMaskContainmentProvider? containment,
        IReadOnlyList<Document> includedDocuments,
        bool offlineExport,
        CancellationToken cancellationToken)
    {
        var pinnedMaskVersionIds = includedDocuments.Select(d => d.MaskVersionId).Distinct().ToList();
        var pinnedMaskVersions = await dbContext.MaskVersions.Where(m => pinnedMaskVersionIds.Contains(m.Id)).ToListAsync(cancellationToken);
        var maskIdByVersion = pinnedMaskVersions.ToDictionary(m => m.Id, m => m.MaskId);
        var admittedKinds = new List<(Guid DocumentId, List<CreatableChild> Kinds)>();
        var admittedMaskVersionIds = new HashSet<Guid>();
        if (containment is not null && offlineExport && includedDocuments.Count > 0)
        {
            var rules = await containment.ForAsync(dbContext, includedDocuments[0].TenantId, cancellationToken);
            foreach (var document in includedDocuments)
            {
                var folderMaskId = maskIdByVersion.GetValueOrDefault(document.MaskVersionId);
                var admits = CreatableChildren.For(rules, document.Id, folderMaskId, isPersonalRoot: document.PersonalOfUserId is not null);
                if (admits.Count == 0)
                {
                    continue;
                }

                foreach (var kind in admits)
                {
                    if (kind.MaskVersionId is { } versionId)
                    {
                        admittedMaskVersionIds.Add(versionId);
                    }
                }

                admittedKinds.Add((document.Id, admits));
            }
        }

        var maskVersionIds = pinnedMaskVersionIds.Concat(admittedMaskVersionIds).Distinct().ToList();
        var maskVersions = await dbContext.MaskVersions.Where(m => maskVersionIds.Contains(m.Id)).ToListAsync(cancellationToken);
        var maskVersionById = maskVersions.ToDictionary(m => m.Id);
        var fieldDefinitions = await dbContext.FieldDefinitions.Where(f => maskVersionIds.Contains(f.MaskVersionId)).ToListAsync(cancellationToken);
        var fieldsByMaskVersion = fieldDefinitions.GroupBy(f => f.MaskVersionId).ToDictionary(g => g.Key, g => g.ToList());
        var createKinds = admittedKinds.Select(entry => new OfflineCreateKindRow(entry.DocumentId,
        [
            .. entry.Kinds.Select(kind =>
            {
                var version = kind.MaskVersionId is { } vid ? maskVersionById.GetValueOrDefault(vid) : null;
                var maskId = version?.MaskId ?? kind.MaskId;
                var fields = version is not null && fieldsByMaskVersion.TryGetValue(version.Id, out var definitions)
                    ? definitions.OrderBy(f => f.SortOrder).ThenBy(f => f.CreatedAt).ThenBy(f => f.Id)
                        .Select(f => OfflineCreateKindRow.Field(f, maskId)).ToList()
                    : [];
                return new OfflineCreateKind(kind.MaskId, kind.MaskVersionId, kind.Name, kind.Folder, kind.Prompt,
                    kind.FolderMask, kind.Icon, kind.RequiredFields, fields);
            }),
        ])).ToList();
        return new OfflineExportMasksResult(maskVersions, fieldsByMaskVersion, createKinds);
    }
}
