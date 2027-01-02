using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.EndToEndTests;

// Per-tenant account-domain policy (ADR 1294): off by default, an account's sign-in e-mail must sit on one of the
// tenant's verified identity domains; a hosting company running one tenant for many organisations turns on
// "allow external account domains" so ahmed@gmx.ch and cheapskate@hotmail.com can sign in. Identity aliases still
// require a verified identity domain either way.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class AccountDomainPolicyTests(E2EApiFactory factory)
{
    private const string Password = "account-1234";

    private async Task<(HttpClient Client, Guid TenantId, string AdminEmail)> AdministratorAsync()
    {
        var (_, _, tenantId) = await factory.SeedServiceAccountAsync(canManageRepositories: false);
        var email = $"account-admin-{Guid.NewGuid():N}@e2e.local";
        await factory.SeedUserAsync(
            tenantId, email, Password, "Account Admin",
            canManageUsers: true, canManageMailRouting: true, canViewAuditLog: true, isTenantAdmin: true);
        return (factory.CreateAuthedClient(await factory.GetUserTokenAsync(email, Password)), tenantId, email);
    }

    private async Task ClaimVerifiedAsync(HttpClient client, string domain, bool isIdentity, bool isReceiving)
    {
        var created = await TestJson.Post(client, "/api/tenant/mail-domains", new { domain, isIdentity, isReceiving });
        factory.Dns.Publish(created.GetProperty("challengeName").GetString()!, created.GetProperty("challengeValue").GetString()!);
        await TestJson.Post(client, $"/api/tenant/mail-domains/{created.GetProperty("id").GetGuid()}/verify", new { });
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString()!;

    private static async Task<JsonElement> FindUserAsync(HttpClient client, string email)
    {
        var page = await TestJson.Get(client, "/api/users?limit=200");
        return page.GetProperty("users").EnumerateArray()
            .Single(u => string.Equals(u.GetProperty("email").GetString(), email, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_sign_in_address_must_sit_on_a_verified_identity_domain_unless_the_tenant_allows_outside_domains()
    {
        var (client, _, _) = await AdministratorAsync();
        using var _c = client;
        var domain = $"ident-{Guid.NewGuid():N}"[..16].ToLowerInvariant() + ".example";
        await ClaimVerifiedAsync(client, domain, isIdentity: true, isReceiving: false);

        // Strict default: an address on a domain this tenant never declared is refused, with the remedy in the message.
        using (var outside = await client.PostAsJsonAsync("/api/users", new { email = "ahmed@gmx.ch", displayName = "Ahmed", password = "Tq7!vR2#mX9k" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
            Assert.Equal("USER_EMAIL_DOMAIN_NOT_IDENTITY", await ErrorCodeAsync(outside));
        }

        var insideEmail = $"inside@{domain}";
        var inside = await TestJson.Post(client, "/api/users", new { email = insideEmail, displayName = "Inside", password = "Zp4!nK8@wQ3r" });
        Assert.Equal(insideEmail, inside.GetProperty("email").GetString());

        // Changing an existing address is held to the same rule.
        var userId = inside.GetProperty("id").GetGuid();
        using (var readdress = await client.PutAsJsonAsync($"/api/users/{userId}/email", new { email = "cheapskate@hotmail.com" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, readdress.StatusCode);
            Assert.Equal("USER_EMAIL_DOMAIN_NOT_IDENTITY", await ErrorCodeAsync(readdress));
        }

        // A tenant administrator turns the switch on; the whole security group is written with If-Match and read back.
        var settings = await TestJson.Get(client, "/api/tenant-settings");
        Assert.False(settings.GetProperty("allowExternalAccountDomains").GetBoolean());
        var updated = await TestJson.Put(client, "/api/tenant-settings/security", new
        {
            requireMfa = false,
            allowPasskeyLogin = true,
            enforceClearance = false,
            allowExternalAccountDomains = true,
        });
        Assert.True(updated.GetProperty("allowExternalAccountDomains").GetBoolean());

        // A client that predates the field sends the group without it: the stored value is kept, never silently reset.
        updated = await TestJson.Put(client, "/api/tenant-settings/security", new
        {
            requireMfa = false,
            allowPasskeyLogin = true,
            enforceClearance = false,
        });
        Assert.True(updated.GetProperty("allowExternalAccountDomains").GetBoolean());

        var ahmed = await TestJson.Post(client, "/api/users", new { email = "ahmed@gmx.ch", displayName = "Ahmed", password = "Tq7!vR2#mX9k" });
        var cheapskate = await TestJson.Post(client, "/api/users", new { email = "cheapskate@hotmail.com", displayName = "Cheapskate", password = "Hm6!bT3$yU2e" });
        Assert.Equal("ahmed@gmx.ch", ahmed.GetProperty("email").GetString());
        Assert.Equal("cheapskate@hotmail.com", cheapskate.GetProperty("email").GetString());

        // Aliases still live on verified identity domains only, whatever the account-domain switch says.
        var ahmedRow = await FindUserAsync(client, "ahmed@gmx.ch");
        var aliasesHref = ahmedRow.GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == "identity-aliases").GetProperty("href").GetString()!;
        using (var alias = await client.PostAsJsonAsync(aliasesHref, new { address = "ahmed.old@gmx.ch" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, alias.StatusCode);
            Assert.Equal("IDENTITY_ALIAS_DOMAIN_NOT_IDENTITY", await ErrorCodeAsync(alias));
        }

        // Switching the policy back off refuses the next outside address again.
        updated = await TestJson.Put(client, "/api/tenant-settings/security", new
        {
            requireMfa = false,
            allowPasskeyLogin = true,
            enforceClearance = false,
            allowExternalAccountDomains = false,
        });
        Assert.False(updated.GetProperty("allowExternalAccountDomains").GetBoolean());
        using (var refused = await client.PostAsJsonAsync("/api/users", new { email = "later@hotmail.com", displayName = "Later", password = "Lw9!cJ4%fN7a" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("USER_EMAIL_DOMAIN_NOT_IDENTITY", await ErrorCodeAsync(refused));
        }

        // The change is in the tenant's audit trail with its before→after.
        var audit = await TestJson.Get(client, "/api/audit-events?action=Tenant.SettingsSecurityUpdated&limit=200");
        Assert.Contains(audit.GetProperty("events").EnumerateArray(),
            e => (e.GetProperty("details").GetString() ?? string.Empty).Contains("Allow external account domains off→on", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Provisioning_declares_the_admin_domain_and_creates_extra_admins_receiving_and_aliases()
    {
        var (clientId, secret) = await factory.SeedPlatformAdministratorAsync();
        using var platform = factory.CreateAuthedClient(await factory.GetTokenAsync(clientId, secret));

        var name = $"Provisioned {Guid.NewGuid():N}";
        var domain = $"prov-{Guid.NewGuid():N}"[..16].ToLowerInvariant() + ".example";
        var aliasDomain = $"alias-{Guid.NewGuid():N}"[..16].ToLowerInvariant() + ".example";
        const string password = "Provision-2026!";
        var adminEmail = $"admin@{domain}";
        var florianEmail = $"florian.hebel@{domain}";

        var created = await TestJson.Post(platform, "/api/tenants", new
        {
            name,
            administratorEmail = adminEmail,
            administratorDisplayName = "Provisioned Admin",
            repositoryName = "Provisioned Repository",
            administratorPassword = password,
            administratorDomainReceives = true,
            additionalAdministrators = new[]
            {
                new { email = florianEmail, displayName = "Florian Hebel" },
            },
            additionalAdministratorAliasDomains = new[] { aliasDomain },
        });

        Assert.Equal(adminEmail, created.GetProperty("tenantAdministrator").GetProperty("email").GetString());
        Assert.Contains(created.GetProperty("additionalAdministrators").EnumerateArray(),
            a => a.GetProperty("email").GetString() == florianEmail);

        // The extra administrator signs in with the same password and holds tenant-administrator rights.
        using var florian = factory.CreateAuthedClient(await factory.GetUserTokenAsync(florianEmail, password));
        var settings = await TestJson.Get(florian, "/api/tenant-settings");
        Assert.Equal("Active", settings.GetProperty("status").GetString());

        // The administrator's domain is declared verified identity AND receiving; the alias domain identity-only.
        var domains = await TestJson.Get(florian, "/api/tenant/mail-domains");
        var adminDomain = domains.GetProperty("domains").EnumerateArray().Single(d => d.GetProperty("domain").GetString() == domain);
        Assert.True(adminDomain.GetProperty("verified").GetBoolean());
        Assert.True(adminDomain.GetProperty("isIdentity").GetBoolean());
        Assert.True(adminDomain.GetProperty("isReceiving").GetBoolean());
        var aliasEntry = domains.GetProperty("domains").EnumerateArray().Single(d => d.GetProperty("domain").GetString() == aliasDomain);
        Assert.True(aliasEntry.GetProperty("verified").GetBoolean());
        Assert.True(aliasEntry.GetProperty("isIdentity").GetBoolean());
        Assert.False(aliasEntry.GetProperty("isReceiving").GetBoolean());

        // The extra administrator carries its confirmed alias on the declared domain.
        var row = await FindUserAsync(florian, florianEmail);
        var aliasesHref = row.GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == "identity-aliases").GetProperty("href").GetString()!;
        var aliases = await TestJson.Get(florian, aliasesHref);
        Assert.Contains(aliases.GetProperty("aliases").EnumerateArray(),
            a => string.Equals(a.GetProperty("address").GetString(), $"florian.hebel@{aliasDomain}", StringComparison.OrdinalIgnoreCase));
    }
}
