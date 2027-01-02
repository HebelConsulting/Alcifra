namespace Alcifra.Domain.Users;

/// <summary>
/// A user's sign-in e-mail address is on a domain the tenant has not declared as a verified identity domain
/// (ADR 1294), and the tenant has not switched on external account domains. Thrown from <c>SaveChanges</c>.
/// </summary>
/// <remarks>
/// An account address decides whose certificates may bind to it under strict binding, so a tenant that declares
/// its identity domains has said which domains it vouches for. A tenant with no identity domains yet is not
/// constrained by this rule — legacy installations keep working until they declare one — while a tenant that
/// needs addresses at outside domains turns on <c>Tenant.AllowExternalAccountDomains</c>.
/// </remarks>
public sealed class UserEmailDomainNotIdentityException : InvalidOperationException
{
    public UserEmailDomainNotIdentityException(string email, string domain)
        : base($"'{email}' is not on one of this tenant's verified identity domains. Register and verify "
            + $"'{domain}' as an identity domain first, or allow external account domains for this tenant.")
    {
        Email = email;
        Domain = domain;
    }

    /// <summary>The address that was refused.</summary>
    public string Email { get; }

    /// <summary>The domain part of the refused address.</summary>
    public string Domain { get; }
}
