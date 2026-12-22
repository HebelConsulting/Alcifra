using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>A migration target is malformed or does not name a usable folder/repository (ADR 1231, slice 3).</summary>
public sealed class MigrationTargetInvalidException(string reason)
    : MigrationException("MIGRATION_TARGET_INVALID", StatusCodes.Status400BadRequest, reason)
{
}
