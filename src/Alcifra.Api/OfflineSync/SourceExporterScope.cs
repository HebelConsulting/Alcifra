using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.SourceExporters;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>Whether one incremental operation may touch a document or parent inside the registered target.</summary>
public sealed record SourceExporterScopeDecision(bool Ok, string Code, string Detail)
{
    public static SourceExporterScopeDecision Allow { get; } = new(true, string.Empty, string.Empty);

    public static SourceExporterScopeDecision Refuse(string code, string detail) => new(false, code, detail);
}

/// <summary>
/// The server-side authorisation scope of an incremental source-exporter batch (ADR 1242, slice 4): documents must
/// sit inside the registered target root AND carry the target's source archive id as origin namespace; a parent may
/// additionally be the target root itself (an existing folder that has no origin key). Structural entity deltas are
/// admitted only through the link table row the migration created for that exporter/source archive.
/// </summary>
public sealed class SourceExporterScope(AlcifraDbContext dbContext)
{
    public const string NotInTarget = "MIGRATION_DOCUMENT_OUTSIDE_TARGET";
    public const string NotOwned = "MIGRATION_ENTITY_NOT_OWNED";
    public const string DocumentMissing = "DOCUMENT_NOT_FOUND";

    public async Task<SourceExporterScopeDecision> EnsureDocumentAsync(
        Guid documentId, MigrationBatchContext context, CancellationToken cancellationToken)
    {
        var doc = await dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.ParentId, d.OriginTenantId })
            .SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return SourceExporterScopeDecision.Refuse(DocumentMissing, "The document was not found.");
        }

        if (doc.OriginTenantId != context.SourceArchiveId)
        {
            return SourceExporterScopeDecision.Refuse(NotInTarget,
                "The document does not belong to this source archive.");
        }

        return await IsWithinTargetAsync(documentId, context.TargetRootDocumentId, cancellationToken)
            ? SourceExporterScopeDecision.Allow
            : SourceExporterScopeDecision.Refuse(NotInTarget, "The document is outside the registered migration target.");
    }

    public async Task<SourceExporterScopeDecision> EnsureParentAsync(
        Guid parentId, MigrationBatchContext context, CancellationToken cancellationToken)
    {
        var doc = await dbContext.Documents
            .Where(d => d.Id == parentId)
            .Select(d => new { d.Id, d.OriginTenantId })
            .SingleOrDefaultAsync(cancellationToken);
        if (doc is null)
        {
            return SourceExporterScopeDecision.Refuse(DocumentMissing, "The parent document was not found.");
        }

        if (context.TargetRootDocumentId is { } rootId && parentId == rootId)
        {
            return SourceExporterScopeDecision.Allow;
        }

        if (doc.OriginTenantId != context.SourceArchiveId)
        {
            return SourceExporterScopeDecision.Refuse(NotInTarget,
                "The parent does not belong to this source archive.");
        }

        return await IsWithinTargetAsync(parentId, context.TargetRootDocumentId, cancellationToken)
            ? SourceExporterScopeDecision.Allow
            : SourceExporterScopeDecision.Refuse(NotInTarget, "The parent is outside the registered migration target.");
    }

    public async Task<Guid?> FindOwnedLinkAsync(
        SourceExporterEntityKind kind, Guid sourceEntityId, MigrationBatchContext context, CancellationToken cancellationToken) =>
        await dbContext.SourceExporterEntityLinks.AsNoTracking()
            .Where(l => l.TenantId == context.TenantId
                && l.SourceExporterId == context.SourceExporterId
                && l.SourceArchiveId == context.SourceArchiveId
                && l.Kind == kind
                && l.SourceEntityId == sourceEntityId)
            .Select(l => (Guid?)l.TargetEntityId)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<bool> IsWithinTargetAsync(
        Guid documentId, Guid? targetRootDocumentId, CancellationToken cancellationToken)
    {
        if (targetRootDocumentId is not { } rootId)
        {
            return false;
        }

        var current = documentId;
        for (var depth = 0; depth < 10_000; depth++)
        {
            if (current == rootId)
            {
                return true;
            }

            var parent = await dbContext.Documents.Where(d => d.Id == current)
                .Select(d => new { d.ParentId }).SingleOrDefaultAsync(cancellationToken);
            if (parent?.ParentId is not { } next)
            {
                return false;
            }

            current = next;
        }

        return false;
    }
}
