using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>Only a tenant administrator may inspect or change the migration opt-in (ADR 1231, slice 3).</summary>
public sealed class MigrationAdministrationRefusedException()
    : MigrationException("MIGRATION_ADMINISTRATION_REFUSED", StatusCodes.Status403Forbidden,
        "Only a tenant administrator can change whether this tenant allows source-exporter migration.")
{
}
