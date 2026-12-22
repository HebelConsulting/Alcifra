using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>The migration-policy request did not say whether migration is enabled.</summary>
public sealed class MigrationPolicyInvalidException()
    : MigrationException("MIGRATION_POLICY_INVALID", StatusCodes.Status400BadRequest,
        "The migration policy request must say whether migration is enabled.")
{
}
