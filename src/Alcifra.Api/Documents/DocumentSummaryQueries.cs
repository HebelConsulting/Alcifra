using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

internal record DocumentSummaryRow(
    Guid Id, string Name, DateTimeOffset CreatedAt, bool HasChildren, bool HasVersions, bool HasSubfolders,
    bool HasReferences, bool OnLegalHold, Guid? CheckedOutByUserId, string? CheckedOutByName, string? LatestObjectKey,
    string? DocumentType, DateOnly? DocumentDate, TimeOnly? DocumentTime, long? SizeBytes, Guid? SensitivityLabelId,
    string? SensitivityLabelName, string? SensitivityLabelColor, int VersionCount, DateTimeOffset? VersionCreatedAt,
    Guid? MaskId, string? CreatedByName, List<string> Tags, string? PersonalKind);

/// <summary>The document's own columns a list row starts from; the rest is completed in batches by
/// <see cref="DocumentSummaryQueries.CompleteAsync"/> (ADR 1236). The derived display columns are joined
/// once in the base query, so a page costs two queries regardless of how many rows it has (#2988).</summary>
internal readonly record struct DocumentBaseRow(
    Guid Id, string Name, DateTimeOffset CreatedAt, Guid? CheckedOutByUserId, Guid? CurrentVersionId, Guid MaskVersionId,
    Guid? SensitivityLabelId, Guid? CreatedByUserId, Guid? ParentId, bool BreaksInheritance, Guid? PersonalRootOwnerId,
    Guid? MaskId, string? MaskName, string? SensitivityLabelName, string? SensitivityLabelColor,
    string? CheckedOutByName, string? CreatedByName);

/// <summary>One reference row joined to the target document's list-row base columns.</summary>
internal sealed record ReferencePageRow(Guid ReferenceId, DateTimeOffset CreatedAt, Guid TargetId, DocumentBaseRow BaseRow);

/// <summary>
/// The one projection of a document into a LIST ROW — its columns, its presentation booleans, its addresses.
/// </summary>
/// <remarks>
/// <para>
/// Shared because a REFERENCE is another appearance of a document, so a referenced row is the same row (#768,
/// #769). It was not: the references listing projected a stub — id, name and four booleans — so every
/// list-row column a reference should carry came back empty, and the contents list drew blank Type / Doc date
/// / Size / Tags cells for exactly those rows. The columns were never broken; only references were.
/// </para>
/// <para>
/// Two copies of this would drift, and the drift is invisible: a column added to one listing simply does not
/// appear in the other, which reads as missing data rather than as a missing projection. That is how the first
/// one went unnoticed.
/// </para>
/// <para>
/// Completed as a base-row query plus two batched queries over the page's ids (ADR 1236, #2988): the version
/// query also carries the current version's object key and creator name, while the child/reference/hold/tag
/// flags share one UNION ALL query. Each query is an indexed lookup over the page's own ids, and the page is
/// bounded by <see cref="Alcifra.Api.Pagination.PageSize"/>.
/// </para>
/// </remarks>
internal static class DocumentSummaryQueries
{
    private const int ChildEdge = 0;
    private const int ReferenceEdge = 1;
    private const int IncomingReferenceEdge = 2;
    private const int LegalHoldEdge = 3;
    private const int TagEdge = 4;

    /// <summary>The base-row query composed into the caller's ordering/filtering query.</summary>
    internal static IQueryable<DocumentBaseRow> BaseRows(AlcifraDbContext db, IQueryable<Document> documents) =>
        from d in documents
        join mv in db.MaskVersions on d.MaskVersionId equals mv.Id into maskVersions
        from mv in maskVersions.DefaultIfEmpty()
        join label in db.SensitivityLabelDefinitions on d.SensitivityLabelId equals (Guid?)label.Id into labels
        from label in labels.DefaultIfEmpty()
        join checkedOutUser in db.Users on d.CheckedOutByUserId equals (Guid?)checkedOutUser.Id into checkoutUsers
        from checkedOutBy in checkoutUsers.DefaultIfEmpty()
        join creatorUser in db.Users on d.CreatedByUserId equals (Guid?)creatorUser.Id into creatorUsers
        from createdBy in creatorUsers.DefaultIfEmpty()
        select new DocumentBaseRow(
            d.Id, d.Name, d.CreatedAt, d.CheckedOutByUserId, d.CurrentVersionId, d.MaskVersionId,
            d.SensitivityLabelId, d.CreatedByUserId, d.ParentId, d.BreaksInheritance, d.PersonalRootOwnerId,
            mv != null ? (Guid?)mv.MaskId : null,
            mv != null ? mv.Name : null,
            label != null ? label.Name : null,
            label != null ? label.Color : null,
            checkedOutBy != null ? checkedOutBy.DisplayName : null,
            createdBy != null ? createdBy.DisplayName : null);

    /// <summary>Fetches one reference batch with its target's base-row columns in ONE query.</summary>
    internal static async Task<List<ReferencePageRow>> ReferencePageAsync(
        AlcifraDbContext db, IQueryable<DocumentReference> references, int take, CancellationToken cancellationToken)
    {
        var raw = await (
                from r in references
                join d in db.Documents on r.TargetDocumentId equals d.Id
                join mv in db.MaskVersions on d.MaskVersionId equals mv.Id into maskVersions
                from mv in maskVersions.DefaultIfEmpty()
                join label in db.SensitivityLabelDefinitions on d.SensitivityLabelId equals (Guid?)label.Id into labels
                from label in labels.DefaultIfEmpty()
                join checkedOutUser in db.Users on d.CheckedOutByUserId equals (Guid?)checkedOutUser.Id into checkoutUsers
                from checkedOutBy in checkoutUsers.DefaultIfEmpty()
                join creatorUser in db.Users on d.CreatedByUserId equals (Guid?)creatorUser.Id into creatorUsers
                from createdBy in creatorUsers.DefaultIfEmpty()
                orderby r.CreatedAt, r.Id
                select new
                {
                    r.Id,
                    r.CreatedAt,
                    TargetId = d.Id,
                    d.Name,
                    DocumentCreatedAt = d.CreatedAt,
                    d.CheckedOutByUserId,
                    d.CurrentVersionId,
                    d.MaskVersionId,
                    d.SensitivityLabelId,
                    d.CreatedByUserId,
                    d.ParentId,
                    d.BreaksInheritance,
                    d.PersonalRootOwnerId,
                    MaskId = mv != null ? (Guid?)mv.MaskId : null,
                    MaskName = mv != null ? mv.Name : null,
                    LabelName = label != null ? label.Name : null,
                    LabelColor = label != null ? label.Color : null,
                    CheckedOutByName = checkedOutBy != null ? checkedOutBy.DisplayName : null,
                    CreatedByName = createdBy != null ? createdBy.DisplayName : null,
                })
            .Take(take)
            .ToListAsync(cancellationToken);

        return [.. raw.Select(x => new ReferencePageRow(
            x.Id,
            x.CreatedAt,
            x.TargetId,
            new DocumentBaseRow(
                x.TargetId, x.Name, x.DocumentCreatedAt, x.CheckedOutByUserId, x.CurrentVersionId, x.MaskVersionId,
                x.SensitivityLabelId, x.CreatedByUserId, x.ParentId, x.BreaksInheritance, x.PersonalRootOwnerId,
                x.MaskId, x.MaskName, x.LabelName, x.LabelColor, x.CheckedOutByName, x.CreatedByName)))];
    }

    /// <summary>Records the document facts already read by a base-row query for the rights lookups.</summary>
    internal static void PrimeFacts(AlcifraDbContext db, IEnumerable<DocumentBaseRow> documents)
    {
        foreach (var document in documents)
        {
            DocumentLookup.Prime(
                db,
                new DocumentFacts(
                    document.Id, document.ParentId, document.BreaksInheritance, document.PersonalRootOwnerId,
                    document.SensitivityLabelId, document.MaskVersionId));
        }
    }

    /// <summary>
    /// Completes the base columns of a page of documents into list rows, preserving the input order. Every
    /// derived column is fetched for the whole page in two queries (versions with creator names, and the
    /// child/reference/hold/tag facts) instead of repeated per row.
    /// </summary>
    internal static async Task<List<DocumentSummaryRow>> CompleteAsync(
        AlcifraDbContext db, IReadOnlyList<DocumentBaseRow> documents, CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
        {
            return [];
        }

        PrimeFacts(db, documents);
        var ids = documents.Select(d => d.Id).ToList();

        // The version query carries no Users join (#3003 follow-up: a listing page joined Users once per version
        // row, though the row only shows the CURRENT version's creator). Read the version columns without the
        // join; the creator name comes from the document's own base row when it is the same person (the common
        // case — an upload's document and version share a creator), and only the remaining distinct creator ids
        // are looked up in one small batch.
        var versionRows = await db.DocumentVersions
            .Where(v => ids.Contains(v.DocumentId))
            .Select(v => new
            {
                v.Id,
                v.DocumentId,
                v.VersionNumber,
                v.Status,
                v.CreatedAt,
                v.DocumentDate,
                v.DocumentTime,
                v.SizeBytes,
                v.CreatedByUserId,
                v.ObjectKey,
            })
            .ToListAsync(cancellationToken);
        var versions = versionRows
            .Select(v => new VersionLite(
                v.Id, v.DocumentId, v.VersionNumber, v.Status, v.CreatedAt, v.DocumentDate, v.DocumentTime,
                v.SizeBytes, v.CreatedByUserId, v.ObjectKey, null))
            .ToList();
        var versionsByDocument = versions.GroupBy(v => v.DocumentId).ToDictionary(g => g.Key, g => g.ToList());
        var currentByDocument = documents.ToDictionary(
            d => d.Id,
            d => PickCurrent(d.CurrentVersionId, versionsByDocument.GetValueOrDefault(d.Id)));

        var creatorIdsToResolve = documents
            .Select(d => (Document: d, Current: currentByDocument.GetValueOrDefault(d.Id)))
            .Where(x => x.Current?.CreatedByUserId is { } creatorId && creatorId != x.Document.CreatedByUserId)
            .Select(x => x.Current!.CreatedByUserId!.Value)
            .Distinct()
            .ToList();
        var creatorNames = creatorIdsToResolve.Count == 0
            ? []
            : await db.Users
                .Where(u => creatorIdsToResolve.Contains(u.Id))
                .Select(u => new { u.Id, u.DisplayName })
                .ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);

        var facts = await LoadSummaryFactsAsync(db, ids, cancellationToken);
        var parents = await PersonalKindRule.ParentsAsync(
            db,
            documents.Where(d => PersonalKindRule.NeedsParent(d.MaskId)).Select(d => d.ParentId),
            cancellationToken);

        var rows = new List<DocumentSummaryRow>(documents.Count);
        foreach (var document in documents)
        {
            var current = currentByDocument.GetValueOrDefault(document.Id);
            if (current is not null)
            {
                current = current with
                {
                    CreatedByName = current.CreatedByUserId is { } creatorId
                        ? (creatorId == document.CreatedByUserId
                            ? document.CreatedByName
                            : creatorNames.GetValueOrDefault(creatorId))
                        : null,
                };
            }

            var versionCount = versionsByDocument.GetValueOrDefault(document.Id)?.Count(v => v.Status == DocumentVersionStatus.Confirmed) ?? 0;
            var createdByName = current?.CreatedByUserId is not null
                ? current.CreatedByName
                : document.CreatedByName;
            var hasVersions = versionsByDocument.ContainsKey(document.Id);
            var parent = document.ParentId is { } parentId ? parents.GetValueOrDefault(parentId) : null;

            rows.Add(new DocumentSummaryRow(
                document.Id,
                document.Name,
                document.CreatedAt,
                facts.HasChildren.Contains(document.Id),
                hasVersions,
                facts.HasSubfolders.Contains(document.Id),
                facts.HasReferences.Contains(document.Id),
                facts.HeldIds.Contains(document.Id),
                document.CheckedOutByUserId,
                document.CheckedOutByName,
                current?.ObjectKey,
                document.MaskName,
                current?.DocumentDate,
                current?.DocumentTime,
                current?.SizeBytes,
                document.SensitivityLabelId,
                document.SensitivityLabelName,
                document.SensitivityLabelColor,
                versionCount,
                current?.CreatedAt,
                document.MaskId,
                createdByName,
                facts.Tags.TryGetValue(document.Id, out var tags) ? tags : [],
                PersonalKindRule.For(document.MaskId, parent?.IsPersonalRoot ?? false, parent?.MaskId)));
        }

        return rows;
    }

    /// <summary>
    /// The child, reference, legal-hold and tag facts of a page in ONE UNION ALL query (#2988), replacing the
    /// separate boolean queries ADR 1236 introduced. Each branch is constrained to the page's own ids.
    /// </summary>
    private static async Task<SummaryFacts> LoadSummaryFactsAsync(
        AlcifraDbContext db, List<Guid> ids, CancellationToken cancellationToken)
    {
        var childEdges = db.Documents
            .Where(c => c.ParentId.HasValue && ids.Contains(c.ParentId.Value))
            .Select(c => new
            {
                RowId = c.ParentId!.Value,
                Kind = ChildEdge,
                HasVersions = db.DocumentVersions.Any(v => v.DocumentId == c.Id),
                Tag = (string?)null,
            });
        var referenceEdges = db.DocumentReferences
            .Where(r => ids.Contains(r.ParentFolderId))
            .Select(r => new
            {
                RowId = r.ParentFolderId,
                Kind = ReferenceEdge,
                HasVersions = db.DocumentVersions.Any(v => v.DocumentId == r.TargetDocumentId),
                Tag = (string?)null,
            });
        var incomingReferences = db.DocumentReferences
            .Where(r => ids.Contains(r.TargetDocumentId))
            .Select(r => new
            {
                RowId = r.TargetDocumentId,
                Kind = IncomingReferenceEdge,
                HasVersions = false,
                Tag = (string?)null,
            });
        var holds =
            from item in db.LegalHoldItems
            where ids.Contains(item.DocumentId)
                && db.LegalHolds.Any(h => h.Id == item.LegalHoldId && h.ReleasedAt == null)
            select new
            {
                RowId = item.DocumentId,
                Kind = LegalHoldEdge,
                HasVersions = false,
                Tag = (string?)null,
            };
        var tags = db.DocumentTags
            .Where(t => ids.Contains(t.DocumentId))
            .Select(t => new
            {
                RowId = t.DocumentId,
                Kind = TagEdge,
                HasVersions = false,
                Tag = (string?)t.Tag,
            });

        var rows = await childEdges
            .Concat(referenceEdges)
            .Concat(incomingReferences)
            .Concat(holds)
            .Concat(tags)
            .ToListAsync(cancellationToken);

        var facts = new SummaryFacts();
        foreach (var row in rows)
        {
            switch (row.Kind)
            {
                case ChildEdge:
                case ReferenceEdge:
                    facts.HasChildren.Add(row.RowId);
                    if (!row.HasVersions)
                    {
                        facts.HasSubfolders.Add(row.RowId);
                    }

                    break;

                case IncomingReferenceEdge:
                    facts.HasReferences.Add(row.RowId);
                    break;

                case LegalHoldEdge:
                    facts.HeldIds.Add(row.RowId);
                    break;

                case TagEdge:
                    if (row.Tag is { } tag)
                    {
                        if (!facts.Tags.TryGetValue(row.RowId, out var list))
                        {
                            list = [];
                            facts.Tags[row.RowId] = list;
                        }

                        list.Add(tag);
                    }

                    break;
            }
        }

        foreach (var list in facts.Tags.Values)
        {
            list.Sort(StringComparer.Ordinal);
        }

        return facts;
    }

    private static VersionLite? PickCurrent(Guid? currentVersionId, List<VersionLite>? versions)
    {
        if (versions is null or { Count: 0 })
        {
            return null;
        }

        if (currentVersionId is { } pinned)
        {
            return versions.FirstOrDefault(v => v.Id == pinned);
        }

        return versions
            .Where(v => v.Status == DocumentVersionStatus.Confirmed)
            .OrderByDescending(v => v.VersionNumber)
            .FirstOrDefault();
    }

    private sealed class SummaryFacts
    {
        public HashSet<Guid> HasChildren { get; } = [];

        public HashSet<Guid> HasSubfolders { get; } = [];

        public HashSet<Guid> HasReferences { get; } = [];

        public HashSet<Guid> HeldIds { get; } = [];

        public Dictionary<Guid, List<string>> Tags { get; } = [];
    }

    private sealed record VersionLite(
        Guid Id, Guid DocumentId, int? VersionNumber, DocumentVersionStatus Status, DateTimeOffset CreatedAt,
        DateOnly DocumentDate, TimeOnly? DocumentTime, long? SizeBytes, Guid? CreatedByUserId, string? ObjectKey,
        string? CreatedByName);
}
