using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Hypermedia;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>
/// Builds a document's mask assignment and index-data resources, shared by their own endpoints and the
/// detail panel embedded in <c>GET /api/documents/{id}?include=panel</c> — one implementation of either.
/// </summary>
public sealed class DocumentMetadataReader(
    AlcifraDbContext dbContext,
    DocumentAccessService access)
{
    public sealed record MaskResourceRead(DocumentMetadataController.MaskAssignmentResource Resource, Guid? ConcurrencyToken);

    public sealed record IndexDataResourceRead(DocumentMetadataController.IndexDataResource Resource, Guid? ConcurrencyToken);

    public async Task<MaskResourceRead> ReadMaskAsync(Guid documentId, Guid? maskVersionId, CancellationToken cancellationToken)
    {
        var token = await dbContext.Documents.Where(d => d.Id == documentId)
            .Select(d => (Guid?)d.ConcurrencyToken).SingleOrDefaultAsync(cancellationToken);

        var resource = new DocumentMetadataController.MaskAssignmentResource
        {
            Links = [new Link("self", $"/api/documents/{documentId}/mask", "GET")],
        };

        if (maskVersionId is not { } id)
        {
            return new MaskResourceRead(resource, token);
        }

        var version = await dbContext.MaskVersions
            .Where(v => v.Id == id)
            .Select(v => new { v.MaskId, v.Name, v.VersionNumber })
            .SingleAsync(cancellationToken);

        resource.Choices = await MaskChoiceList.ForAsync(dbContext, documentId, version.MaskId, cancellationToken);
        resource.MaskId = version.MaskId;
        resource.MaskVersionId = id;
        resource.Name = version.Name;
        resource.VersionNumber = version.VersionNumber;

        // The mask DEFINITION — where this assignment's field definitions live, and therefore what an index
        // editor needs before it can offer a single box (#729, ADR 0688).
        resource.Links.Add(new Link("definition", $"/api/masks/{version.MaskId}", "GET"));

        return new MaskResourceRead(resource, token);
    }

    public async Task<IndexDataResourceRead> ReadIndexDataAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var token = await dbContext.Documents.Where(d => d.Id == documentId)
            .Select(d => (Guid?)d.ConcurrencyToken).SingleOrDefaultAsync(cancellationToken);

        var maskId = await dbContext.Documents.Where(d => d.Id == documentId)
            .Join(dbContext.MaskVersions, d => d.MaskVersionId, v => (Guid?)v.Id, (_, v) => (Guid?)v.MaskId)
            .FirstOrDefaultAsync(cancellationToken);

        // FIELD position first (ADR 0761 — the pane shows fields in the mask's display order), then Ordinal
        // within a list field, tie-broken on Id (#703): the tie-break gives a STABLE order to rows written
        // before ordinals existed, which all share 0 — arbitrary, but no longer different each read.
        var rows = await dbContext.FieldValues
            .Where(v => v.DocumentId == documentId)
            .Join(dbContext.FieldDefinitions, v => v.FieldDefinitionId, f => f.Id, (v, f) => new { f.Id, f.Name, f.DataType, f.SortOrder, v.Value, v.Ordinal, v.SetByMachine, v.MachineValue, ValueId = v.Id })
            .OrderBy(r => r.SortOrder).ThenBy(r => r.Ordinal).ThenBy(r => r.ValueId)
            .ToListAsync(cancellationToken);

        var fields = rows
            .GroupBy(r => new { r.Id, r.Name, r.DataType })
            .Select(g =>
            {
                // Only a field a content refresher can overwrite carries a badge (#2880): ordinary and seeded
                // masks serve null origins and null readings, which every client renders without a badge.
                var tracked = IndexOriginPolicy.Tracks(maskId, g.Key.Name);
                return new DocumentMetadataController.FieldValueGroup
                {
                    FieldDefinitionId = g.Key.Id,
                    FieldName = g.Key.Name,
                    DataType = g.Key.DataType.ToString(),
                    Values = g.Select(r => r.Value).ToList(),
                    Origins = g.Select(r => tracked ? OriginOf(r.SetByMachine) : null).ToList(),
                    MachineValues = g.Select(r => tracked ? r.MachineValue : null).ToList(),
                };
            })
            .ToList();

        await InsertUnsetTogglesAsync(documentId, fields, rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First().SortOrder), cancellationToken);
        await ResolveDocumentReferencesAsync(fields, cancellationToken);

        return new IndexDataResourceRead(new DocumentMetadataController.IndexDataResource
        {
            Fields = fields,
            Links = [new Link("self", $"/api/documents/{documentId}/index-data", "GET")],
        }, token);
    }

    // An unset Toggle is disabled, not absent (ADR 1047), so it has a row where the mask places it, with no values.
    private async Task InsertUnsetTogglesAsync(Guid documentId, List<DocumentMetadataController.FieldValueGroup> fields, Dictionary<Guid, int> positions, CancellationToken cancellationToken)
    {
        var toggles = await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"])
            .Where(d => d.Id == documentId)
            .Join(dbContext.FieldDefinitions, d => d.MaskVersionId, f => f.MaskVersionId, (d, f) => f)
            .Where(f => f.DataType == Domain.Masks.FieldDataType.Toggle && !f.IsList)
            .OrderBy(f => f.SortOrder)
            .Select(f => new { f.Id, f.Name, f.SortOrder })
            .ToListAsync(cancellationToken);
        foreach (var toggle in toggles.Where(t => !positions.ContainsKey(t.Id)))
        {
            var after = fields.FindIndex(f => positions[f.FieldDefinitionId] > toggle.SortOrder);
            fields.Insert(after < 0 ? fields.Count : after, new DocumentMetadataController.FieldValueGroup
            {
                FieldDefinitionId = toggle.Id,
                FieldName = toggle.Name,
                DataType = nameof(Domain.Masks.FieldDataType.Toggle),
            });
            positions[toggle.Id] = toggle.SortOrder;
        }
    }

    private static string? OriginOf(bool? setByMachine) => setByMachine switch
    {
        true => "extracted",
        false => "edited",
        _ => null,
    };

    /// <summary>Fills in <see cref="DocumentMetadataController.FieldValueGroup.Targets"/> for every DocumentReference field.</summary>
    private async Task ResolveDocumentReferencesAsync(List<DocumentMetadataController.FieldValueGroup> fields, CancellationToken cancellationToken)
    {
        var groups = fields.Where(f => f.DataType == nameof(FieldDataType.DocumentReference)).ToList();
        if (groups.Count == 0)
        {
            return;
        }

        var ids = groups.SelectMany(g => g.Values)
            .Select(v => Guid.TryParse(v, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();

        // The tenant and soft-delete filters do the first half of the work: a target that was purged, or is
        // in the recycle bin, simply does not come back and therefore resolves to unavailable.
        var names = await dbContext.Documents.Where(d => ids.Contains(d.Id))
            .Select(d => new { d.Id, d.Name }).ToDictionaryAsync(d => d.Id, d => d.Name, cancellationToken);
        var rights = await access.GetCallerRightsForManyAsync(names.Keys.ToList(), cancellationToken);

        foreach (var group in groups)
        {
            group.Targets = group.Values.Select(value =>
            {
                var target = new DocumentMetadataController.DocumentReferenceTarget();
                if (!Guid.TryParse(value, out var id))
                {
                    return target;   // not an id at all — shape is enforced on write, but a read must not throw
                }

                target.Id = id;
                if (names.TryGetValue(id, out var name) && rights.TryGetValue(id, out var right) && right.CanSee)
                {
                    target.Name = name;
                    target.Links = [new Link("document", $"/api/documents/{id}", "GET")];
                }

                return target;
            }).ToList();
        }
    }
}
