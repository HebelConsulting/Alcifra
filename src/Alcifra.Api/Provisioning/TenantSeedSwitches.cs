using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Provisioning;

/// <summary>
/// Configuration-driven tenant switches the stack's own seeders set at startup (ADR 1294) — one helper for every
/// seeded tenant, so the Demo and Crypto seeds cannot drift apart on a test-harness switch.
/// </summary>
internal static class TenantSeedSwitches
{
    /// <summary>
    /// Turns the tenant's external-account-domain switch on when <paramref name="configurationKey"/> is true. The
    /// UI/demo test harnesses seed arbitrary users on outside domains; production and kiosk leave it off.
    /// </summary>
    public static async Task AllowExternalAccountDomainsIfConfiguredAsync(
        AlcifraDbContext dbContext, IConfiguration configuration, Guid tenantId, string configurationKey,
        CancellationToken cancellationToken = default)
    {
        if (!configuration.GetValue(configurationKey, false))
        {
            return;
        }

        var tenant = await dbContext.Tenants.IgnoreQueryFilters(["TenantFilter"])
            .SingleAsync(t => t.Id == tenantId, cancellationToken);
        if (tenant.AllowExternalAccountDomains)
        {
            return;
        }

        tenant.AllowExternalAccountDomains = true;
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
