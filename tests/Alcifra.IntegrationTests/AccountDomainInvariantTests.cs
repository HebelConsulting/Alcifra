using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.IntegrationTests;

// ADR 1294: a user's sign-in address must sit on a verified identity domain of its tenant unless the tenant has
// switched on external account domains; identity aliases always require one. Enforced at SaveChanges, so every
// write path — API, import, seeding — meets the same rule.
public class AccountDomainInvariantTests
{
    private static async Task<(SqliteConnection Connection, AlcifraDbContext Db)> ContextAsync()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var db = new AlcifraDbContext(
            new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection).Options,
            new CurrentTenantAccessor());
        await db.Database.EnsureCreatedAsync();
        return (connection, db);
    }

    private static Tenant AddTenant(AlcifraDbContext db, bool allowExternal = false)
    {
        var tenant = new Tenant
        {
            Id = Guid.NewGuid(),
            Name = $"T-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
            AllowExternalAccountDomains = allowExternal,
        };
        db.Tenants.Add(tenant);
        return tenant;
    }

    private static TenantMailDomain IdentityDomain(Tenant tenant, string domain, bool verified = true) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant.Id,
        Domain = domain,
        CreatedAt = DateTimeOffset.UtcNow,
        VerifiedAt = verified ? DateTimeOffset.UtcNow : null,
    };

    private static User NewUser(Tenant tenant, string email) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant.Id,
        Email = email,
        DisplayName = "Person",
        IsActive = true,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task A_new_address_on_an_undeclared_domain_is_refused_with_strict_default()
    {
        var (connection, db) = await ContextAsync();
        await using var _ = connection;
        await using var __ = db;
        var tenant = AddTenant(db);
        db.TenantMailDomains.Add(IdentityDomain(tenant, "example.com"));
        await db.SaveChangesAsync();

        db.Users.Add(NewUser(tenant, "someone@outside.example"));
        var refused = await Assert.ThrowsAsync<UserEmailDomainNotIdentityException>(() => db.SaveChangesAsync());
        Assert.Equal("someone@outside.example", refused.Email);
        Assert.Equal("OUTSIDE.EXAMPLE", refused.Domain);
    }

    [Fact]
    public async Task An_address_on_a_verified_identity_domain_is_accepted_but_an_unverified_one_is_not()
    {
        var (connection, db) = await ContextAsync();
        await using var _ = connection;
        await using var __ = db;
        var tenant = AddTenant(db);
        db.TenantMailDomains.Add(IdentityDomain(tenant, "example.com"));
        db.TenantMailDomains.Add(IdentityDomain(tenant, "pending.example", verified: false));
        await db.SaveChangesAsync();

        db.Users.Add(NewUser(tenant, "ok@example.com"));
        await db.SaveChangesAsync();

        db.Users.Add(NewUser(tenant, "early@pending.example"));
        await Assert.ThrowsAsync<UserEmailDomainNotIdentityException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task The_external_account_domains_switch_admits_any_domain_but_aliases_still_need_a_verified_identity_domain()
    {
        var (connection, db) = await ContextAsync();
        await using var _ = connection;
        await using var __ = db;
        var tenant = AddTenant(db, allowExternal: true);
        db.TenantMailDomains.Add(IdentityDomain(tenant, "example.com"));
        await db.SaveChangesAsync();

        var ahmed = NewUser(tenant, "ahmed@gmx.ch");
        db.Users.Add(ahmed);
        await db.SaveChangesAsync();

        db.UserIdentityAliases.Add(new UserIdentityAlias
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            UserId = ahmed.Id,
            Address = "ahmed.old@gmx.ch",
            NormalizedAddress = "AHMED.OLD@GMX.CH",
            ConfirmedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task A_tenant_with_no_identity_domains_yet_is_grandfathered()
    {
        var (connection, db) = await ContextAsync();
        await using var _ = connection;
        await using var __ = db;
        var tenant = AddTenant(db);
        db.Users.Add(NewUser(tenant, "legacy@old.example"));
        await db.SaveChangesAsync();
    }
}
