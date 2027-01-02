using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// The Crypto demo tenant's people (owner, 2026-10-24, ADR 1294): admin founds it, and the four seeded people
// (florian.hebel, mihaela.hebel, alexandros.papadopoulos and thomas.amrein) run it as further tenant
// administrators; tanja is a regular user. Asked of the tenant the factory's CryptoDemo:* seed really created,
// because the kiosk reseeds it from this code every night.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class CryptoDemoUsersTests
{
    private readonly E2EApiFactory _factory;

    public CryptoDemoUsersTests(E2EApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData("florian.hebel", true)]
    [InlineData("mihaela.hebel", true)]
    [InlineData("alexandros.papadopoulos", true)]
    [InlineData("thomas.amrein", true)]
    [InlineData("tanja", false)]
    public async Task A_seeded_Crypto_user_is_an_administrator_exactly_when_the_owner_said_so(string localPart, bool administrator)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var email = $"{localPart}@{E2EApiFactory.CryptoAdminEmail.Split('@')[1]}";
        var tenant = await db.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Name == E2EApiFactory.CryptoTenantName);

        var user = await db.Users.IgnoreQueryFilters(["TenantFilter"])
            .SingleAsync(u => u.TenantId == tenant.Id && u.NormalizedEmail == email.ToUpperInvariant());

        Assert.True(user.IsActive);
        Assert.Equal(administrator, user.IsTenantAdmin);
        // An administrator holds every system right, like the founding one (TenantAdministratorRights); a regular
        // user none of them — spot-checked on the two #1241 was about and the one that opens personal spaces.
        Assert.Equal(administrator, user.CanReleaseResources);
        Assert.Equal(administrator, user.CanBlockResources);
        Assert.Equal(administrator, user.CanAccessWithoutGrant);

        // Everyone works in the repository through the same grant, so a demoted administrator keeps it.
        Assert.True(await db.AclEntries.IgnoreQueryFilters(["TenantFilter"])
            .AnyAsync(a => a.DocumentId == tenant.StandardRepositoryId && a.UserId == user.Id && a.CanReadContent && a.CanCreateSubItems));
    }

    // ADR 1039/1294: every seeded Crypto user keeps a confirmed alias on the former login domain, so a reader
    // certificate issued for the former address still names its holder. The admin's former address is crypt@;
    // the seeded people keep their former local parts; thomas@ was removed on purpose, so thomas.amrein's alias
    // carries its full local part.
    [Fact]
    public async Task Every_seeded_user_has_a_confirmed_alias_on_the_former_domain()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Alcifra.Infrastructure.Persistence.AlcifraDbContext>();
        var tenant = await db.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Name == E2EApiFactory.CryptoTenantName);
        foreach (var (account, former) in new[]
        {
            ("admin", "crypt"),
            ("florian.hebel", "florian"),
            ("mihaela.hebel", "mihaela"),
            ("alexandros.papadopoulos", "alex"),
            ("tanja", "tanja"),
            ("thomas.amrein", "thomas.amrein"),
        })
        {
            var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.TenantId == tenant.Id && u.NormalizedEmail == $"{account}@{E2EApiFactory.CryptoAdminEmail.Split('@')[1]}".ToUpperInvariant());
            var alias = await db.UserIdentityAliases.IgnoreQueryFilters().SingleAsync(a => a.UserId == user.Id && a.NormalizedAddress == $"{former}@{E2EApiFactory.CryptoFormerDomain}".ToUpperInvariant());
            Assert.NotNull(alias.ConfirmedAt);
        }
    }

    [Fact]
    public async Task The_Crypto_tenant_owns_its_domain_as_identity_and_receiving_and_its_alias_domains_are_identity_only()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Alcifra.Infrastructure.Persistence.AlcifraDbContext>();
        var tenant = await db.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Name == E2EApiFactory.CryptoTenantName);
        var domain = E2EApiFactory.CryptoAdminEmail.Split('@')[1];
        var rows = await db.TenantMailDomains.IgnoreQueryFilters(["TenantFilter"])
            .Where(d => d.TenantId == tenant.Id).ToListAsync();

        var own = Assert.Single(rows, d => d.Domain == domain);
        Assert.True(own.IsIdentity);
        Assert.True(own.IsReceiving);
        Assert.NotNull(own.VerifiedAt);

        var former = Assert.Single(rows, d => d.Domain == E2EApiFactory.CryptoFormerDomain);
        Assert.True(former.IsIdentity);
        Assert.False(former.IsReceiving);
    }

    [Fact]
    public async Task An_account_named_in_the_aliases_setting_gets_that_address_as_a_confirmed_alias()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Alcifra.Infrastructure.Persistence.AlcifraDbContext>();
        var tenant = await db.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Name == E2EApiFactory.CryptoTenantName);
        var florian = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.TenantId == tenant.Id && u.NormalizedEmail == $"florian.hebel@{E2EApiFactory.CryptoAdminEmail.Split('@')[1]}".ToUpperInvariant());

        var own = await db.UserIdentityAliases.IgnoreQueryFilters().SingleAsync(a => a.NormalizedAddress == E2EApiFactory.CryptoOwnAddress.ToUpperInvariant());

        Assert.Equal(florian.Id, own.UserId);
        Assert.NotNull(own.ConfirmedAt);
    }
}
