using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Reads the OUTGOING state of the document writes a save is about to make, for modules that review them
/// (ABI 2.8, ADR 1179). Runs BEFORE the save; nothing here writes.
/// </summary>
/// <remarks>
/// Same three-entity reach as <see cref="ModuleProjectionCollector"/>: a document, its index values and its versions.
/// The values are combined from the database and the tracker, because SaveChanges must validate what the save will
/// leave behind — not what was stored before it (a field replacement deletes the old rows and adds new ones in one
/// save). Reads are AsNoTracking with the tracker overlaid, so a query does not materialise a stale second copy of a
/// row this save is changing.
/// </remarks>
internal static class ModuleDocumentWriteCollector
{
    internal static async Task<List<ModuleDocumentWrite>> CollectAsync(
        AlcifraDbContext db, IReadOnlyCollection<Guid> reviewedMasks, CancellationToken cancellationToken)
    {
        if (reviewedMasks.Count == 0)
        {
            return [];
        }

        var tracker = db.ChangeTracker;
        var candidateIds = new HashSet<Guid>();
        var documents = new Dictionary<Guid, Document>();
        var newDocumentIds = new HashSet<Guid>();

        foreach (var entry in tracker.Entries<Document>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified && !DocumentChangeStamper.IsStampOnly(entry))
            {
                candidateIds.Add(entry.Entity.Id);
                documents[entry.Entity.Id] = entry.Entity;
                if (entry.State == EntityState.Added)
                {
                    newDocumentIds.Add(entry.Entity.Id);
                }
            }
        }

        foreach (var entry in tracker.Entries<FieldValue>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                candidateIds.Add(DocumentIdOf(entry));
            }
        }

        candidateIds.Remove(Guid.Empty);
        if (candidateIds.Count == 0)
        {
            return [];
        }

        var unknown = candidateIds.Where(id => !documents.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            var fetched = await db.Documents
                .IgnoreQueryFilters(["SoftDeleteFilter"])
                .AsNoTracking()
                .Where(d => unknown.Contains(d.Id))
                .ToListAsync(cancellationToken);
            foreach (var document in fetched)
            {
                documents[document.Id] = document;
            }
        }

        var versionIds = documents.Values
            .Select(d => d.MaskVersionId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        var maskByVersion = new Dictionary<Guid, Guid>();
        if (versionIds.Count > 0)
        {
            foreach (var row in await db.MaskVersions.AsNoTracking()
                         .Where(v => versionIds.Contains(v.Id))
                         .Select(v => new { v.Id, v.MaskId })
                         .ToListAsync(cancellationToken))
            {
                maskByVersion[row.Id] = row.MaskId;
            }

            foreach (var entry in tracker.Entries<MaskVersion>())
            {
                if (versionIds.Contains(entry.Entity.Id))
                {
                    maskByVersion[entry.Entity.Id] = entry.Entity.MaskId;
                }
            }
        }

        var changed = documents.Values
            .Where(d => maskByVersion.TryGetValue(d.MaskVersionId, out var maskId) && reviewedMasks.Contains(maskId))
            .ToList();
        if (changed.Count == 0)
        {
            return [];
        }

        var documentIds = changed.Select(d => d.Id).ToList();
        var outgoingVersions = changed.Select(d => d.MaskVersionId).Distinct().ToList();

        // Field definitions of the outgoing mask versions, including any carried in the tracker by this save.
        var definitions = new Dictionary<Guid, (Guid VersionId, string Name)>();
        foreach (var definition in await db.FieldDefinitions.AsNoTracking()
                     .Where(f => outgoingVersions.Contains(f.MaskVersionId))
                     .Select(f => new { f.Id, f.MaskVersionId, f.Name })
                     .ToListAsync(cancellationToken))
        {
            definitions[definition.Id] = (definition.MaskVersionId, definition.Name);
        }

        foreach (var entry in tracker.Entries<FieldDefinition>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified && outgoingVersions.Contains(entry.Entity.MaskVersionId))
            {
                definitions[entry.Entity.Id] = (entry.Entity.MaskVersionId, entry.Entity.Name);
            }
        }

        var namesByVersion = definitions.Values
            .GroupBy(d => d.VersionId)
            .ToDictionary(g => g.Key, g => g.Select(d => d.Name).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList());
        var nameByDefinition = definitions.ToDictionary(d => d.Key, d => d.Value.Name);

        // Stored values, then this save's FieldValue changes overlaid by row id — the outgoing set.
        var valuesByDocument = new Dictionary<Guid, Dictionary<Guid, (int Ordinal, Guid DefinitionId, string Value)>>();
        foreach (var value in await db.FieldValues.AsNoTracking()
                     .Where(v => documentIds.Contains(v.DocumentId))
                     .ToListAsync(cancellationToken))
        {
            if (!nameByDefinition.ContainsKey(value.FieldDefinitionId))
            {
                continue;
            }

            var map = MapFor(valuesByDocument, value.DocumentId);
            map[value.Id] = (value.Ordinal, value.FieldDefinitionId, value.Value);
        }

        foreach (var entry in tracker.Entries<FieldValue>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            var documentId = DocumentIdOf(entry);
            if (!documentIds.Contains(documentId))
            {
                continue;
            }

            var map = MapFor(valuesByDocument, documentId);
            if (entry.State == EntityState.Deleted)
            {
                map.Remove(entry.Entity.Id);
                continue;
            }

            if (nameByDefinition.ContainsKey(entry.Entity.FieldDefinitionId))
            {
                map[entry.Entity.Id] = (entry.Entity.Ordinal, entry.Entity.FieldDefinitionId, entry.Entity.Value);
            }
        }

        var writes = new List<ModuleDocumentWrite>(changed.Count);
        foreach (var document in changed)
        {
            var values = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var name in namesByVersion.GetValueOrDefault(document.MaskVersionId) ?? [])
            {
                values[name] = [];
            }

            if (valuesByDocument.TryGetValue(document.Id, out var map))
            {
                foreach (var group in map
                             .Where(kv => nameByDefinition.ContainsKey(kv.Value.DefinitionId))
                             .OrderBy(kv => kv.Value.Ordinal)
                             .ThenBy(kv => kv.Key)
                             .GroupBy(kv => nameByDefinition[kv.Value.DefinitionId]))
                {
                    values[group.Key] = [.. group.Select(kv => kv.Value.Value)];
                }
            }

            writes.Add(new ModuleDocumentWrite(
                document.Id,
                document.TenantId,
                maskByVersion[document.MaskVersionId],
                document.ParentId,
                newDocumentIds.Contains(document.Id),
                await IsTopLevelAsync(db, document, cancellationToken),
                document.PersonalRootOwnerId is not null,
                values));
        }

        return writes;
    }

    private static Dictionary<Guid, (int Ordinal, Guid DefinitionId, string Value)> MapFor(
        Dictionary<Guid, Dictionary<Guid, (int Ordinal, Guid DefinitionId, string Value)>> valuesByDocument, Guid documentId)
    {
        if (!valuesByDocument.TryGetValue(documentId, out var map))
        {
            map = [];
            valuesByDocument[documentId] = map;
        }

        return map;
    }

    private static async Task<bool> IsTopLevelAsync(AlcifraDbContext db, Document document, CancellationToken cancellationToken)
    {
        if (document.ParentId is not { } parentId)
        {
            return false;
        }

        var trackedParent = db.ChangeTracker.Entries<Document>()
            .FirstOrDefault(e => e.Entity.Id == parentId)?.Entity;
        if (trackedParent is not null)
        {
            return trackedParent.ParentId is null;
        }

        var parent = await db.Documents
            .IgnoreQueryFilters(["SoftDeleteFilter"])
            .AsNoTracking()
            .Where(d => d.Id == parentId)
            .Select(d => new { d.ParentId })
            .FirstOrDefaultAsync(cancellationToken);
        return parent is not null && parent.ParentId is null;
    }

    private static Guid DocumentIdOf(EntityEntry<FieldValue> entry) =>
        entry.State == EntityState.Deleted
            ? entry.Property(f => f.DocumentId).OriginalValue
            : entry.Entity.DocumentId;
}
