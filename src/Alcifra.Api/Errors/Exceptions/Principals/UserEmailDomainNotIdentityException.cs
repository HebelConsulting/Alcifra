using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Principals;

// A user's sign-in address is on a domain the tenant has not declared as a verified identity domain (ADR 1294),
// and the tenant has not allowed external account domains. Thrown when an endpoint states the refusal itself;
// SaveChanges carries the same rule as a backstop for every other path.
public sealed class UserEmailDomainNotIdentityException(string email, string domain)
    : PrincipalException("USER_EMAIL_DOMAIN_NOT_IDENTITY", StatusCodes.Status400BadRequest,
        $"'{email}' is not on one of this tenant's verified identity domains. Register and verify "
        + $"'{domain}' as an identity domain first, or allow external account domains for this tenant.");
