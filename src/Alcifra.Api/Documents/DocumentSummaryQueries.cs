using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

internal record DocumentSummaryRow(Guid Id, string Name, DateTimeOffset CreatedAt, bool HasChildren, bool HasVersions, bool HasSubfolders, bool HasReferences, bool OnLegalHold, Guid? CheckedOutByUserId, string? CheckedOutByName, string? LatestObjectKey, string? DocumentType, DateOnly? DocumentDate, TimeOnly? DocumentTime, long? SizeBytes, Guid? SensitivityLabelId, string? SensitivityLabelName, string? SensitivityLabelColor, int VersionCount, DateTimeOffset? VersionCreatedAt, Guid? MaskId, string? CreatedByName);

/// <summary>The document's own columns a list row starts from; the rest is completed in batches by
/// <see cref="DocumentSummaryQueries.CompleteAsync"/> (ADR 1236).</summary>
internal readonly record struct DocumentBaseRow(Guid Id, string Name, DateTimeOffset CreatedAt, Guid? CheckedOutByUserId, Guid? CurrentVersionId, Guid MaskVersionId, Guid? SensitivityLabelId, Guid? CreatedByUserId);

/// <summary>
/// The one projection of a document into a LIST ROW — its columns, its presentation booleans, its addresses.
/// </summary>
/// <remarks>
/// <para>
/// Shared because a REFERENCE is another appearance of a document, so a referenced row is the same row (#768,
/// #769). It was not: the references listing projected a stub — id, name and four booleans — so every
/// list-row column a reference should carry came back empty, and the contents list drew blank Type, Doc date,
/// Size and Tags cells for exactly those rows. The columns were never broken; only references were.
/// </para>
/// <para>
/// Two copies of this would drift, and the drift is invisible: a column added to one listing simply does not
/// appear in the other, which reads as missing data rather than as a missing projection. That is how the first
/// one went unnoticed.
/// </para>
/// <para>
/// Completed as a base-row query plus a handful of batched queries over the page's ids (ADR 1236): the
/// former single-statement projection carried about twenty correlated subqueries per row and took seconds on
/// a folder of a few hundred rows under load. Here every query is an indexed lookup or aggregate over the
/// page's own ids, and the page is bounded by <see cref="Alcifra.Api.Pagination.PageSize"/>.
/// </para>
/// </remarks>
internal static class DocumentSummaryQueries
{
    /// <summary>The base-row projection composed into the caller's ordering/filtering query.</summary>
    internal static readonly Expression<Func<Document, DocumentBaseRow>> BaseRow = d => new DocumentBaseRow(
        d.Id, d.Name, d.CreatedAt, d.CheckedOutByUserId, d.CurrentVersionId, d.MaskVersionId, d.SensitivityLabelId, d.CreatedByUserId);

    /// <summary>A page's tags, batched — one query however many rows, never one per row (ADR 0557).</summary>
    internal static async Task<Dictionary<Guid, List<string>>> TagsForAsync(
        AlcifraDbContext db, List<Guid> documentIds, CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0)
        {
            return [];
        }

        return (await db.DocumentTags
                .Where(t => documentIds.Contains(t.DocumentId))
                .OrderBy(t => t.Tag)
                .Select(t => new { t.DocumentId, t.Tag })
                .ToListAsync(cancellationToken))
            .GroupBy(t => t.DocumentId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Tag).ToList());
    }

    /// <summary>
    /// Completes the base columns of a page of documents into list rows, preserving the input order. Every
    /// derived column is fetched for the whole page in one query (versions, flags, labels, users, masks) instead
    /// of a correlated subquery repeated per row.
    /// </summary>
    internal static async Task<List<DocumentSummaryRow>> CompleteAsync(
        AlcifraDbContext db, IReadOnlyList<DocumentBaseRow> documents, CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
        {
            return [];
        }

        var ids = documents.Select(d => d.Id).ToList();
        var pinnedIds = documents
            .Where(d => d.CurrentVersionId is not null)
            .Select(d => d.CurrentVersionId!.Value)
            .Distinct()
            .ToList();

        // Every confirmed version plus a pinned version (which may be Pending, though normally Confirmed):
        // enough to pick the current version and count confirmed versions without one query per row.
        var versions = await db.DocumentVersions
            .Where(v => ids.Contains(v.DocumentId) && (v.Status == DocumentVersionStatus.Confirmed || pinnedIds.Contains(v.Id)))
            .Select(v => new VersionLite(v.Id, v.DocumentId, v.VersionNumber, v.Status, v.CreatedAt, v.DocumentDate,
                v.DocumentTime, v.SizeBytes, v.CreatedByUserId))
            .ToListAsync(cancellationToken);
        var versionsByDocument = versions.GroupBy(v => v.DocumentId).ToDictionary(g => g.Key, g => g.ToList());

        // Pick each row's current version before fetching its (larger) object key: only one key per row is needed.
        var currentByDocument = documents.ToDictionary(
            d => d.Id,
            d => PickCurrent(d.CurrentVersionId, versionsByDocument.GetValueOrDefault(d.Id)));
        var currentVersionIds = currentByDocument.Values
            .Where(v => v is not null)
            .Select(v => v!.Id)
            .Distinct()
            .ToList();
        var objectKeys = currentVersionIds.Count == 0
            ? []
            : await db.DocumentVersions
                .Where(v => currentVersionIds.Contains(v.Id))
                .Select(v => new { v.Id, v.ObjectKey })
                .ToDictionaryAsync(v => v.Id, v => v.ObjectKey, cancellationToken);

        var versionedIds = (await db.DocumentVersions
                .Where(v => ids.Contains(v.DocumentId))
                .Select(v => v.DocumentId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var childParentIds = (await db.Documents
                .Where(c => c.ParentId.HasValue && ids.Contains(c.ParentId.Value))
                .Select(c => c.ParentId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var subfolderParentIds = (await db.Documents
                .Where(c => c.ParentId.HasValue && ids.Contains(c.ParentId.Value)
                    && !db.DocumentVersions.Any(v => v.DocumentId == c.Id))
                .Select(c => c.ParentId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var referenceFolderIds = (await db.DocumentReferences
                .Where(r => ids.Contains(r.ParentFolderId))
                .Select(r => r.ParentFolderId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var referenceSubfolderIds = (await db.DocumentReferences
                .Where(r => ids.Contains(r.ParentFolderId) && !db.DocumentVersions.Any(v => v.DocumentId == r.TargetDocumentId))
                .Select(r => r.ParentFolderId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var referencedIds = (await db.DocumentReferences
                .Where(r => ids.Contains(r.TargetDocumentId))
                .Select(r => r.TargetDocumentId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var heldIds = (await db.LegalHoldItems
                .Where(i => ids.Contains(i.DocumentId)
                    && db.LegalHolds.Any(h => h.Id == i.LegalHoldId && h.ReleasedAt == null))
                .Select(i => i.DocumentId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var maskVersionIds = documents.Select(d => d.MaskVersionId).Distinct().ToList();
        var masks = await db.MaskVersions
            .Where(mv => maskVersionIds.Contains(mv.Id))
            .Select(mv => new { mv.Id, mv.Name, mv.MaskId })
            .ToDictionaryAsync(mv => mv.Id, mv => new MaskLite(mv.Name, mv.MaskId), cancellationToken);

        var labelIds = documents.Where(d => d.SensitivityLabelId is not null).Select(d => d.SensitivityLabelId!.Value).Distinct().ToList();
        var labels = labelIds.Count == 0
            ? []
            : await db.SensitivityLabelDefinitions
                .Where(l => labelIds.Contains(l.Id))
                .Select(l => new { l.Id, l.Name, l.Color })
                .ToDictionaryAsync(l => l.Id, l => new LabelLite(l.Name, l.Color), cancellationToken);

        var userIds = documents
            .Select(d => d.CheckedOutByUserId)
            .Concat(documents.Select(d => OwnerId(d, currentByDocument.GetValueOrDefault(d.Id))))
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        var userNames = userIds.Count == 0
            ? []
            : await db.Users
                .Where(u => userIds.Contains(u.Id))
                .Select(u => new { u.Id, u.DisplayName })
                .ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);

        var rows = new List<DocumentSummaryRow>(documents.Count);
        foreach (var document in documents)
        {
            var current = currentByDocument.GetValueOrDefault(document.Id);
            var versionCount = versionsByDocument.GetValueOrDefault(document.Id)?.Count(v => v.Status == DocumentVersionStatus.Confirmed) ?? 0;
            var ownerId = OwnerId(document, current);
            var mask = masks.GetValueOrDefault(document.MaskVersionId);
            var label = document.SensitivityLabelId is { } labelId ? labels.GetValueOrDefault(labelId) : null;

            rows.Add(new DocumentSummaryRow(
                document.Id,
                document.Name,
                document.CreatedAt,
                childParentIds.Contains(document.Id) || referenceFolderIds.Contains(document.Id),
                versionedIds.Contains(document.Id),
                subfolderParentIds.Contains(document.Id) || referenceSubfolderIds.Contains(document.Id),
                referencedIds.Contains(document.Id),
                heldIds.Contains(document.Id),
                document.CheckedOutByUserId,
                document.CheckedOutByUserId is { } checkedOutBy ? userNames.GetValueOrDefault(checkedOutBy) : null,
                current is not null ? objectKeys.GetValueOrDefault(current.Id) : null,
                mask?.Name,
                current?.DocumentDate,
                current?.DocumentTime,
                current?.SizeBytes,
                document.SensitivityLabelId,
                label?.Name,
                label?.Color,
                versionCount,
                current?.CreatedAt,
                mask?.MaskId,
                ownerId is { } by ? userNames.GetValueOrDefault(by) : null));
        }

        return rows;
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

    private static Guid? OwnerId(DocumentBaseRow document, VersionLite? current) =>
        current?.CreatedByUserId ?? document.CreatedByUserId;

    private sealed record VersionLite(
        Guid Id, Guid DocumentId, int? VersionNumber, DocumentVersionStatus Status, DateTimeOffset CreatedAt,
        DateOnly DocumentDate, TimeOnly? DocumentTime, long? SizeBytes, Guid? CreatedByUserId);

    private sealed record MaskLite(string Name, Guid MaskId);

    private sealed record LabelLite(string Name, string? Color);
}
