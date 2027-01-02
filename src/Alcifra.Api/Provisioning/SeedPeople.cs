using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Api.Documents;
using Alcifra.Application.Security;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Provisioning;

/// <summary>One of the people seeded as a tenant administrator in the showcase tenants (ADR 1294).</summary>
internal sealed record SeedPerson(string LocalPart, string DisplayName)
{
    public string Email(string domain) => $"{LocalPart}@{domain}";
}

/// <summary>
/// The people every seeded tenant carries as tenant administrators, and the confirmed aliases their reader
/// certificates are matched by (ADR 1294). One list for Demo, Crypto and the showcase tenants, so an address is
/// spelled the same everywhere.
/// </summary>
internal static class SeedPeople
{
    internal static readonly SeedPerson[] Administrators =
    [
        new("florian.hebel", "Florian Hebel"),
        new("mihaela.hebel", "Mihaela Hebel"),
        new("alexandros.papadopoulos", "Alexandros Papadopoulos"),
        new("thomas.amrein", "Thomas Amrein"),
    ];

    internal static List<AdditionalTenantAdministrator> AdditionalAdministrators(string domain) =>
        [.. Administrators.Select(p => new AdditionalTenantAdministrator(p.Email(domain), p.DisplayName))];

    /// <summary>
    /// The former local part of a personal account, used for the Crypto tenant's legacy aliases
    /// (<c>florian@demo.alcifra.dev</c>, <c>crypt@demo.alcifra.dev</c>, …). Thomas's <c>thomas@</c> address was
    /// removed on purpose; the other three keep their former addresses as aliases (ADR 1039/1041).
    /// </summary>
    internal static string? LegacyLocalPart(string localPart) => localPart switch
    {
        "admin" => "crypt",
        "florian.hebel" => "florian",
        "mihaela.hebel" => "mihaela",
        "alexandros.papadopoulos" => "alex",
        "tanja" or "lukas" or "sofia" => localPart,
        _ => null,
    };

    /// <summary>
    /// Finds or creates the seeded administrators on an EXISTING tenant (a kept database), so a volume that
    /// predates the per-domain seeding gains the same accounts instead of waiting for the next wipe. The caller has
    /// already declared the identity domains the addresses need.
    /// </summary>
    internal static async Task<List<(SeedPerson Person, User User)>> EnsureAdministratorsAsync(
        IServiceProvider services, AlcifraDbContext db, Tenant tenant, string adminDomain, string password,
        DateTimeOffset now, Func<string, Guid>? idFor)
    {
        if (PasswordPolicy.Refusal(password) is { } refusal)
        {
            throw new Alcifra.Api.Errors.Exceptions.Principals.PasswordRefusedException(refusal);
        }

        var hasher = new PasswordHasher<User>();
        var result = new List<(SeedPerson, User)>();
        var created = new List<Guid>();
        foreach (var person in Administrators)
        {
            var email = person.Email(adminDomain);
            var normalized = email.ToUpperInvariant();
            var user = await db.Users.IgnoreQueryFilters(["TenantFilter"])
                .FirstOrDefaultAsync(u => u.TenantId == tenant.Id && u.NormalizedEmail == normalized);
            if (user is null)
            {
                user = new User
                {
                    Id = idFor?.Invoke($"user/{person.LocalPart}") ?? Guid.NewGuid(),
                    TenantId = tenant.Id,
                    Email = email,
                    DisplayName = person.DisplayName,
                    IsActive = true,
                    ImapShowAllDocuments = true,
                    CreatedAt = now,
                };
                TenantAdministratorRights.GrantAll(user);
                user.PasswordHash = hasher.HashPassword(user, password);
                db.Users.Add(user);
                await db.SaveChangesAsync();
                created.Add(user.Id);

                await services.GetRequiredService<PersonalRepositoryProvisioner>().EnsureAsync(
                    user.Id, tenant.Id, CancellationToken.None,
                    idFor is null ? null : slug => idFor($"personal/extra/{person.LocalPart}/{slug}"), now);

                if (tenant.StandardRepositoryId is { } repositoryId
                    && !await db.AclEntries.IgnoreQueryFilters(["TenantFilter"])
                        .AnyAsync(a => a.TenantId == tenant.Id && a.DocumentId == repositoryId && a.UserId == user.Id))
                {
                    db.AclEntries.Add(new AclEntry
                    {
                        Id = idFor?.Invoke($"acl/repository/{person.LocalPart}") ?? Guid.NewGuid(),
                        TenantId = tenant.Id,
                        DocumentId = repositoryId,
                        UserId = user.Id,
                        CanSee = true,
                        CanReadContent = true,
                        CanEditContent = true,
                        CanEditIndexData = true,
                        CanDelete = true,
                        CanCreateSubItems = true,
                        CanManagePermissions = true,
                        CreatedAt = now,
                    });
                    await db.SaveChangesAsync();
                }
            }

            result.Add((person, user));
        }

        if (created.Count > 0)
        {
            await DemoSeedItems.EnableDavAndImapAsync(db, hasher, password, [.. created], now);
        }

        return result;
    }

    internal static string[] Domains(string? commaSeparated) =>
        [.. (commaSeparated ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Trim().TrimEnd('.').ToLowerInvariant())
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Adds confirmed aliases for <paramref name="user"/>, skipping anything that is already an account address or
    /// alias of the tenant. The invariant still checks every alias's domain is a verified identity domain.
    /// </summary>
    internal static async Task AddAliasesAsync(
        AlcifraDbContext db, Guid tenantId, User user, IEnumerable<string> addresses,
        DateTimeOffset now, Func<string, Guid>? idFor)
    {
        var taken = new HashSet<string>(
            await db.Users.IgnoreQueryFilters(["TenantFilter"])
                .Where(u => u.TenantId == tenantId).Select(u => u.NormalizedEmail).ToListAsync(),
            StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(await db.UserIdentityAliases.IgnoreQueryFilters(["TenantFilter"])
            .Where(a => a.TenantId == tenantId).Select(a => a.NormalizedAddress).ToListAsync());

        var added = false;
        foreach (var raw in addresses)
        {
            var address = raw.Trim().ToLowerInvariant();
            if (address.Length == 0
                || string.Equals(address, user.NormalizedEmail, StringComparison.OrdinalIgnoreCase)
                || !taken.Add(address))
            {
                continue;
            }

            db.UserIdentityAliases.Add(new UserIdentityAlias
            {
                Id = idFor?.Invoke($"alias/{address}") ?? Guid.NewGuid(),
                TenantId = tenantId,
                UserId = user.Id,
                Address = address,
                NormalizedAddress = address.ToUpperInvariant(),
                ConfirmedAt = now,
                CreatedAt = now,
            });
            added = true;
        }

        if (added)
        {
            await db.SaveChangesAsync();
        }
    }
}
