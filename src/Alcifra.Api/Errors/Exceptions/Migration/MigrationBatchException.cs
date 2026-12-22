using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>A source-exporter migration batch is malformed or carries an operation not allowed for migration.</summary>
public sealed class MigrationBatchException(string reason)
    : MigrationException("MIGRATION_BATCH_INVALID", StatusCodes.Status400BadRequest, reason)
{
}
