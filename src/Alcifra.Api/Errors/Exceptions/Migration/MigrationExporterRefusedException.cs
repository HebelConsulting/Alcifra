using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>The caller or certificate is not a usable registered source exporter for this migration batch (ADR 1231).</summary>
public sealed class MigrationExporterRefusedException(string reason)
    : MigrationException("MIGRATION_EXPORTER_REFUSED", StatusCodes.Status403Forbidden, reason)
{
}
