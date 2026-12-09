using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Pages.Account;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.IntegrationTests;

// The login page's passkey-button aggregate (#2714): all / some / none over the ACTIVE tenants. The button is
// discoverable (username-less), so this aggregate is the most the page can honestly say; the per-tenant refusal in
// OnPostPasskeyLoginAsync remains the control. A deactivated tenant cannot sign in and must not count.
public class PasskeyLoginAvailabilityTests
{
    private static async Task<PasskeyLoginAvailability> AvailabilityAsync(params (bool Allows, TenantStatus Status)[] tenants)
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor();
        using var db = new AlcifraDbContext(
            new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection).Options, accessor);
        await db.Database.EnsureCreatedAsync();

        var index = 0;
        foreach (var (allows, status) in tenants)
        {
            index++;
            db.Tenants.Add(new Tenant
            {
                Id = Guid.NewGuid(),
                Name = $"T{index}",
                CreatedAt = DateTimeOffset.UtcNow,
                Status = status,
                DeactivatedAt = status == TenantStatus.Deactivated ? DateTimeOffset.UtcNow : null,
                AllowPasskeyLogin = allows,
            });
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return await PasskeyLoginSettings.ForInstallationAsync(db);
    }

    [Fact]
    public async Task No_active_tenant_allowing_it_offers_nothing() =>
        Assert.Equal(PasskeyLoginAvailability.None,
            await AvailabilityAsync((false, TenantStatus.Active), (false, TenantStatus.Active)));

    [Fact]
    public async Task An_installation_with_no_tenants_offers_nothing() =>
        Assert.Equal(PasskeyLoginAvailability.None, await AvailabilityAsync());

    [Fact]
    public async Task A_mix_is_the_depends_on_your_tenant_state() =>
        Assert.Equal(PasskeyLoginAvailability.Some,
            await AvailabilityAsync((true, TenantStatus.Active), (false, TenantStatus.Active)));

    [Fact]
    public async Task All_active_tenants_allowing_it_is_the_plain_state() =>
        Assert.Equal(PasskeyLoginAvailability.All,
            await AvailabilityAsync((true, TenantStatus.Active), (true, TenantStatus.Active)));

    [Fact]
    public async Task A_deactivated_tenant_does_not_count() =>
        // One active tenant allows it, a DEACTIVATED one does not: still the plain state — the deactivated tenant
        // cannot sign in, and counting it would pin the hint at "depends on your tenant" forever.
        Assert.Equal(PasskeyLoginAvailability.All,
            await AvailabilityAsync((true, TenantStatus.Active), (false, TenantStatus.Deactivated)));
}
