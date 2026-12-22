using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>An initial migration may only target a new repository or an empty folder (ADR 1231, slice 3).</summary>
public sealed class MigrationTargetNotEmptyException(Guid targetFolderId)
    : MigrationException("MIGRATION_TARGET_NOT_EMPTY", StatusCodes.Status409Conflict,
        $"Migration target folder {targetFolderId} is not empty; an initial migration may only target an empty folder or a new repository.")
{
}
