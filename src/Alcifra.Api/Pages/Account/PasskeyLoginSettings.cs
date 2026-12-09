using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Pages.Account;

/// <summary>What the installation's ACTIVE tenants allow, for the login page's passkey button (#2714).</summary>
public enum PasskeyLoginAvailability
{
    /// <summary>No active tenant allows passwordless passkey sign-in — the button is not offered.</summary>
    None,

    /// <summary>Some active tenants allow it, some do not — the button carries the "depends on your tenant" line.</summary>
    Some,

    /// <summary>Every active tenant allows it — the button shows plainly.</summary>
    All,
}

/// <summary>
/// The login page's passkey-button aggregate (#2714): the button is username-less (discoverable), so the page cannot
/// know a person's tenant before the authenticator answers — all / some / none over the ACTIVE tenants is the most
/// it can honestly say. The OFFER follows this aggregate; the CONTROL stays server-side
/// (<c>OnPostPasskeyLoginAsync</c> refuses a tenant that disallows passkey login, whatever the page showed).
/// </summary>
public static class PasskeyLoginSettings
{
    public static async Task<PasskeyLoginAvailability> ForInstallationAsync(
        AlcifraDbContext dbContext, CancellationToken cancellationToken = default)
    {
        // IgnoreQueryFilters(["TenantFilter"]) — the login-time rule: this request is anonymous, so the ambient
        // tenant filter's TenantId == null predicate would otherwise exclude every real row.
        var allows = await dbContext.Tenants
            .IgnoreQueryFilters(["TenantFilter"])
            .Where(t => t.Status == TenantStatus.Active)
            .Select(t => t.AllowPasskeyLogin)
            .ToListAsync(cancellationToken);

        // Suspended tenants are not counted at all: they cannot sign in, so their settings must not hold the
        // installation's hint in the mixed state forever.
        return allows.Count == 0 ? PasskeyLoginAvailability.None
            : allows.All(allow => allow) ? PasskeyLoginAvailability.All
            : allows.Any(allow => allow) ? PasskeyLoginAvailability.Some
            : PasskeyLoginAvailability.None;
    }
}
