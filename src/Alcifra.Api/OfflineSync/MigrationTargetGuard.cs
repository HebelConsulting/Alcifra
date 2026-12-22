using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Migration;
using Alcifra.Domain.OfflineSync;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Checks a source-exporter migration target (ADR 1231, slice 3): a new repository name that is unused, or an
/// existing folder/repository root with no child documents (soft-deleted children included, so restoring one
/// later cannot make the target non-empty under a second migration). Called when the batch is created and again
/// before the first entry is applied, so a target that changed in between is refused.
/// </summary>
public sealed class MigrationTargetGuard(AlcifraDbContext dbContext)
{
    public async Task EnsureTargetAsync(MigrationTargetKind kind, Guid? folderId, string? name, CancellationToken cancellationToken)
    {
        if (kind == MigrationTargetKind.NewRepository)
        {
            var trimmed = name?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 500)
            {
                throw new MigrationTargetInvalidException("A new migration repository needs a name of at most 500 characters.");
            }

            if (await dbContext.Documents.AnyAsync(d => d.ParentId == null && d.Name == trimmed, cancellationToken))
            {
                throw new MigrationTargetInvalidException($"A repository named '{trimmed}' already exists in this tenant.");
            }

            return;
        }

        if (folderId is not { } targetId || targetId == Guid.Empty)
        {
            throw new MigrationTargetInvalidException("An existing-folder migration target needs a folder id.");
        }

        var target = await dbContext.Documents
            .Where(d => d.Id == targetId)
            .Select(d => new { d.Id, d.Name })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new MigrationTargetInvalidException($"Migration target folder {targetId} does not exist.");

        if (await dbContext.DocumentVersions.AnyAsync(v => v.DocumentId == target.Id, cancellationToken))
        {
            throw new MigrationTargetInvalidException($"Migration target {targetId} is a document, not an empty folder.");
        }

        if (await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"])
                .AnyAsync(d => d.ParentId == target.Id, cancellationToken))
        {
            throw new MigrationTargetNotEmptyException(targetId);
        }
    }
}
