using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>This tenant has not enabled source-exporter migration operations (ADR 1231, slice 3).</summary>
public sealed class MigrationNotEnabledException()
    : MigrationException("MIGRATION_NOT_ENABLED", StatusCodes.Status403Forbidden,
        "This tenant does not allow source-exporter migration operations.")
{
}
