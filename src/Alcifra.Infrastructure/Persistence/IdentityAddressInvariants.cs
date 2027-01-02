using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// An address names at most one person in a tenant (ADR 1015), and an account's sign-in address lives on a domain
/// the tenant has vouched for (ADR 1294), enforced from <c>SaveChanges</c>.
/// </summary>
/// <remarks>
/// <para>
/// A user's own address is unique per tenant by its index, and an identity alias by its own; neither index can see the
/// other table. So an alias that equals another user's address, or an address changed to one that is somebody's alias,
/// is refused here, at the one door every write uses. Left to the endpoints, the next path that adds a user (an import,
/// a seeder) would make one address name two people, and certificate binding would accept a key for either.
/// </para>
/// <para>
/// An alias also belongs to a user of its own tenant and sits on a verified identity domain (ADR 1015). The API
/// refuses each case first with a specific error; this is the guarantee behind it, thrown as
/// <see cref="InvalidOperationException"/> like the context's other invariants.
/// </para>
/// <para>
/// A user's sign-in address must also be on one of the tenant's verified identity domains, unless the tenant has
/// switched on external account domains (ADR 1294). A tenant with no verified identity domains yet is not judged —
/// existing installations predate the rule and keep their accounts — while every tenant born through provisioning
/// starts with its administrator's domain declared.
/// </para>
/// </remarks>
internal static class IdentityAddressInvariants
{
    internal static async Task ValidateAsync(AlcifraDbContext db, CancellationToken cancellationToken)
    {
        var aliases = db.ChangeTracker.Entries<UserIdentityAlias>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified)
            .Select(e => e.Entity)
            .ToList();
        var readdressed = db.ChangeTracker.Entries<User>()
            .Where(e => e.State is EntityState.Added
                || (e.State is EntityState.Modified && e.Property(u => u.NormalizedEmail).IsModified))
            .Select(e => e.Entity)
            .ToList();

        if (aliases.Count == 0 && readdressed.Count == 0)
        {
            return;
        }

        var tenantIds = aliases.Select(a => a.TenantId)
            .Concat(readdressed.Select(u => u.TenantId))
            .Distinct()
            .ToList();

        // IgnoreQueryFilters with the row's own tenant: a seeder writes with no ambient tenant, where the filter
        // would match nothing and every check below would pass.
        foreach (var alias in aliases)
        {
            var owner = await db.Users.IgnoreQueryFilters()
                .Where(u => u.Id == alias.UserId)
                .Select(u => new { u.TenantId })
                .FirstOrDefaultAsync(cancellationToken);
            var ownerTenant = owner?.TenantId
                ?? readdressed.FirstOrDefault(u => u.Id == alias.UserId)?.TenantId;
            if (ownerTenant is { } tenant && tenant != alias.TenantId)
            {
                throw new InvalidOperationException(
                    $"Identity alias {alias.Id} belongs to user {alias.UserId} of another tenant.");
            }

            if (await db.Users.IgnoreQueryFilters()
                    .AnyAsync(u => u.TenantId == alias.TenantId && u.NormalizedEmail == alias.NormalizedAddress, cancellationToken)
                || readdressed.Any(u => u.TenantId == alias.TenantId && u.NormalizedEmail == alias.NormalizedAddress))
            {
                throw new InvalidOperationException(
                    $"The identity alias '{alias.Address}' is the address of a user in this tenant.");
            }
        }

        foreach (var user in readdressed)
        {
            if (await db.UserIdentityAliases.IgnoreQueryFilters()
                    .AnyAsync(a => a.TenantId == user.TenantId && a.NormalizedAddress == user.NormalizedEmail, cancellationToken))
            {
                throw new InvalidOperationException(
                    $"The address '{user.Email}' is an identity alias of a user in this tenant.");
            }
        }

        // Identity domains and the tenant's account-domain switch, current plus whatever this save is changing:
        // a seeder often adds a domain and its first users in the same SaveChanges, and the check must see both.
        var storedDomains = await db.TenantMailDomains.IgnoreQueryFilters(["TenantFilter"])
            .Where(d => tenantIds.Contains(d.TenantId))
            .Select(d => new { d.Id, d.TenantId, d.NormalizedDomain, d.IsIdentity, d.VerifiedAt })
            .ToListAsync(cancellationToken);
        var domains = storedDomains.ToDictionary(d => d.Id);
        foreach (var entry in db.ChangeTracker.Entries<TenantMailDomain>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                domains[entry.Entity.Id] = new
                {
                    entry.Entity.Id,
                    entry.Entity.TenantId,
                    entry.Entity.NormalizedDomain,
                    entry.Entity.IsIdentity,
                    entry.Entity.VerifiedAt,
                };
            }
            else if (entry.State is EntityState.Deleted)
            {
                domains.Remove(entry.Entity.Id);
            }
        }

        var identityDomainsByTenant = domains.Values
            .Where(d => d.IsIdentity && d.VerifiedAt is not null)
            .GroupBy(d => d.TenantId)
            .ToDictionary(g => g.Key, g => g.Select(d => d.NormalizedDomain).ToHashSet(StringComparer.Ordinal));

        // The tenant switch, from tracked edits where there are any, else the stored row (absent row = default false).
        var allowExternal = await db.Tenants
            .Where(t => tenantIds.Contains(t.Id))
            .Select(t => new { t.Id, t.AllowExternalAccountDomains })
            .ToDictionaryAsync(t => t.Id, t => t.AllowExternalAccountDomains, cancellationToken);
        foreach (var entry in db.ChangeTracker.Entries<Tenant>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                allowExternal[entry.Entity.Id] = entry.Entity.AllowExternalAccountDomains;
            }
        }

        foreach (var alias in aliases)
        {
            var domain = DomainOf(alias.Address);
            if (domain is null
                || !identityDomainsByTenant.TryGetValue(alias.TenantId, out var tenantDomains)
                || !tenantDomains.Contains(domain))
            {
                throw new InvalidOperationException(
                    $"The identity alias '{alias.Address}' is not on one of this tenant's verified identity domains.");
            }
        }

        foreach (var user in readdressed)
        {
            if (allowExternal.GetValueOrDefault(user.TenantId))
            {
                continue;   // this tenant admits accounts at outside domains (ADR 1294)
            }

            if (!identityDomainsByTenant.TryGetValue(user.TenantId, out var tenantDomains) || tenantDomains.Count == 0)
            {
                continue;   // legacy/unconfigured tenant: no identity domain has been declared yet
            }

            var domain = DomainOf(user.Email);
            if (domain is null || !tenantDomains.Contains(domain))
            {
                throw new UserEmailDomainNotIdentityException(user.Email, domain ?? string.Empty);
            }
        }
    }

    private static string? DomainOf(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var at = address.LastIndexOf('@');
        if (at < 0 || at == address.Length - 1)
        {
            return null;
        }

        var domain = address[(at + 1)..].Trim().TrimEnd('.');
        return domain.Length == 0 ? null : domain.ToUpperInvariant();
    }
}
