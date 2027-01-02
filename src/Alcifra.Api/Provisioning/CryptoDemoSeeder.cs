using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Provisioning;

// Env-driven idempotent seed of the ENCRYPTED demo tenant (ADR 0813, ADR 1294) — the tenant the kiosk lists in
// Encryption:Tenants so the encryption service (AlcifraEncryptionService ADR 0007) can be exercised on a live
// stack WITHOUT touching the public demo tenant: same shape as DemoDataSeeder (ADR 0214) and
// InteropTenantSeeder (ADR 0585), a no-op unless the CryptoDemo:* config is present.
//
// It seeds the tenant with admin (the founding tenant administrator), the four seeded people as further tenant
// administrators (florian.hebel, mihaela.hebel, alexandros.papadopoulos, thomas.amrein), tanja as a regular user
// and Kristall's Lukas and Sofia — all IMAP/WebDAV-enabled with the one configured password — and files Kristall
// Holding AG's whole sample archive into it (the same KristallSamples the Demo and Manual tenants use, core
// #2590), so a mail client and a Strict capture run find the same familiar content the manual calls by name.
// Ids are deterministic (DemoId, #781) for the same reason the demo tenant's are: the kiosk reseeds from scratch
// nightly, and fresh GUIDs each morning would hand every caching IMAP client a brand-new server wearing
// yesterday's names.
public static class CryptoDemoSeeder
{
    public static async Task SeedIfConfiguredAsync(IServiceProvider services, IConfiguration configuration)
    {
        var tenantName = configuration["CryptoDemo:Tenant:Name"];
        var adminEmail = configuration["CryptoDemo:Administrator:Email"];
        var password = configuration["CryptoDemo:Password"];

        if (string.IsNullOrWhiteSpace(tenantName)
            || string.IsNullOrWhiteSpace(adminEmail)
            || string.IsNullOrWhiteSpace(password))
        {
            return;
        }

        var dbContext = services.GetRequiredService<AlcifraDbContext>();

        // IgnoreQueryFilters: this runs at startup where the ambient tenant is whatever an earlier seeder
        // left set (or none), so the tenant filter would make this existence check a lie.
        if (await dbContext.Tenants.IgnoreQueryFilters()
                .Where(t => t.Name == tenantName && t.Status == TenantStatus.Active)
                .FirstOrDefaultAsync() is { } existingTenant)
        {
            var existingNow = DateTimeOffset.UtcNow;
            services.GetRequiredService<CurrentTenantAccessor>().TenantId = existingTenant.Id;
            await DeclareDomainsAsync(dbContext, configuration, existingTenant.Id, adminEmail, existingNow);
            await TenantSeedSwitches.AllowExternalAccountDomainsIfConfiguredAsync(
                dbContext, configuration, existingTenant.Id, "CryptoDemo:AllowExternalAccountDomains");
            await SeedPeople.EnsureAdministratorsAsync(services, dbContext, existingTenant,
                KristallSamples.MailDomain(adminEmail), password, existingNow, slug => DemoId.For(existingTenant.Id, slug));
            await AddAliasesAsync(dbContext, configuration, existingTenant.Id, adminEmail, existingNow,
                slug => DemoId.For(existingTenant.Id, slug));
            return;
        }

        var tenantId = DemoId.Root(tenantName);
        var domain = KristallSamples.MailDomain(adminEmail);
        var provisioned = await services.GetRequiredService<ITenantProvisioningService>().ProvisionAsync(
            tenantName,
            adminEmail,
            configuration["CryptoDemo:Administrator:DisplayName"] ?? "Crypto Admin",
            configuration["CryptoDemo:RepositoryName"],
            password,
            idFor: slug => slug == "tenant" ? tenantId : DemoId.For(tenantId, slug),
            recoveryCertificatePem: ConfiguredRecoveryCertificate.Read(services, "CryptoDemo"),
            additionalAdministrators: SeedPeople.AdditionalAdministrators(domain),
            administratorDomainReceives: true);

        // The document seeding below reads masks and relies on SaveChanges' required-field validation, all
        // tenant-filtered — so point the accessor at the new tenant, like DemoDataSeeder does.
        services.GetRequiredService<CurrentTenantAccessor>().TenantId = provisioned.TenantId;
        var now = DateTimeOffset.UtcNow;
        await DeclareDomainsAsync(dbContext, configuration, provisioned.TenantId, adminEmail, now);
        await TenantSeedSwitches.AllowExternalAccountDomainsIfConfiguredAsync(
            dbContext, configuration, provisioned.TenantId, "CryptoDemo:AllowExternalAccountDomains");

        var hasher = new PasswordHasher<User>();

        // Tanja is the one plain user besides Kristall's Lukas and Sofia; the four seeded people are tenant
        // administrators, created by provisioning with the same initial password.
        var tanja = new User
        {
            Id = DemoId.For(tenantId, "user/tanja"),
            TenantId = provisioned.TenantId,
            Email = $"tanja@{domain}",
            DisplayName = "Tanja",
            IsActive = true,
            CreatedAt = now,
            // The proof of concept reads DOCUMENTS over IMAP, so the synthetic-message view must be on.
            ImapShowAllDocuments = true,
        };
        tanja.PasswordHash = hasher.HashPassword(tanja, password);
        dbContext.Users.Add(tanja);

        // The admin reads over IMAP too — and a phone signs in with the same password, so the IMAP/WebDAV
        // credentials are seeded for everyone rather than minted per stack (the Interop lesson: a secret
        // shown once dies with every `down -v`).
        var admin = await dbContext.Users.SingleAsync(u => u.Id == provisioned.AdministratorId);
        admin.ImapShowAllDocuments = true;
        await dbContext.SaveChangesAsync();
        var seededUsers = await dbContext.Users
            .Where(u => u.TenantId == provisioned.TenantId
                && (u.Id == provisioned.AdministratorId || u.Id == tanja.Id || u.Email.EndsWith("@" + domain)))
            .ToListAsync();
        await DemoSeedItems.EnableDavAndImapAsync(dbContext, hasher, password,
            [.. seededUsers.Select(u => u.Id)], now);

        // Working rights on the root repository for the plain seeded user — enough to see, read and file, so the
        // phones' IMAP trees show the repository and its documents. The administrators see it through the bypass
        // anyway (and provisioning already granted it); the grant keeps their rights unchanged should one be demoted.
        dbContext.AclEntries.Add(new AclEntry
        {
            Id = DemoId.For(tenantId, "acl/repository/tanja"),
            TenantId = provisioned.TenantId,
            DocumentId = provisioned.RepositoryId,
            UserId = tanja.Id,
            CanSee = true,
            CanReadContent = true,
            CanEditContent = true,
            CanEditIndexData = true,
            CanCreateSubItems = true,
            CreatedAt = now,
        });

        await dbContext.SaveChangesAsync();

        await AddModuleSetupAsync(services, dbContext, configuration, provisioned, admin.Id, now);

        // The same Kristall Holding AG archive the Demo and Manual tenants file (ADR 0932/1014), through the same
        // builder — one seed, no copies: the strict captures (core #2590) take the manual's figures and the demo films
        // from the SAME content, so what a reader opens sealed here is what the manual calls by name. Its own
        // folder-slug prefix keeps this tenant's ids its own; the two former SampleData examples are gone with it.
        // Every document travels the same finalizer path an interactive upload takes (ADR 0545) — on this tenant that
        // is the path whose bytes leave as application/pkcs7-mime, which is the point of the Crypto demo.
        await KristallSamples.SeedAsync(services, provisioned, now, password, new KristallSamples.KristallOptions(
            FolderSlugPrefix: "crypto/",
            LinkTokenSeed: "simplarchive-crypto-seewelle-service-agreement-v1"));

        // After Kristall's Lukas and Sofia exist too, so every seeded login keeps its former-domain aliases.
        await AddAliasesAsync(dbContext, configuration, provisioned.TenantId, adminEmail, now,
            slug => DemoId.For(tenantId, slug));
    }

    // The unattended setup principal (ADR 0870): the nightly reset wipes every enrolment (certificates are
    // documents), so something has to activate the Encryption Module and re-enrol the readers each morning
    // with nobody present — and a scripted human login was rejected as MFA-fragile. A no-op unless
    // CryptoDemo:ServiceAccount:ClientId/ClientSecret are configured, like every seeded principal.
    //
    // NARROW on purpose. CanManageModules and nothing else at system level, and its grant confined to one
    // folder that BREAKS inheritance: the repository's grants to the seeded users do not reach in (the administrators see it by their bypass), and its
    // own grant does not reach out to the seeded archive. It files the licence here, and the module's
    // "Reader certificates" folder is placed here through the module's parent setting. CanManagePermissions
    // on this folder only is what lets it grant the module's own principal (`Module: Encryption`, created at
    // activation, so it cannot be granted at seed time) — and it can grant no more than it holds.
    //
    // The folder's id is DemoId.For(tenant, "folder/administration"); crypto-seed.sh derives the same UUIDv5.
    private static async Task AddModuleSetupAsync(
        IServiceProvider services, AlcifraDbContext dbContext, IConfiguration configuration,
        ProvisionedTenant provisioned, Guid adminId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(configuration["CryptoDemo:ServiceAccount:ClientId"]))
        {
            return;
        }

        var folderMaskVersion = await dbContext.MaskVersions
            .SingleAsync(v => v.MaskId == WellKnownMaskIds.Folder && v.IsCurrent);
        var administration = await DemoSeedItems.AddFolderAsync(dbContext, provisioned.TenantId,
            provisioned.RepositoryId, "Administration", adminId, now, folderMaskVersion.Id, "administration");
        // Broken with no entry copied down: a break snapshots what is in force at that moment, and the
        // repository's grants are exactly what must not be inherited here.
        administration.BreaksInheritance = true;

        var seeded = await SeededServiceAccount.AddIfConfiguredAsync(services, dbContext, configuration, "CryptoDemo",
            provisioned.TenantId, grantOn: administration.Id,
            // CanManageRepositories since v0.47.0: the Messenger's kiosk setup creates its repository (ADR 0949).
            rights: account => (account.CanManageModules, account.CanManageRepositories) = (true, true),
            grant: entry =>
            {
                entry.CanSee = true;
                entry.CanReadContent = true;
                entry.CanEditContent = true;
                entry.CanEditIndexData = true;
                entry.CanCreateSubItems = true;
                entry.CanManagePermissions = true;
            });

        // The "Demo logins" password store (ADR 0966): crypto-seed.sh creates it at the top of the standard repository
        // (provisioning made the Crypto repository the standard one), breaks its inheritance and grants the seeded readers.
        // That needs, ON THE REPOSITORY ROOT, exactly these five rights and nothing more:
        //   see                 find the repository, and the store again on a re-run;
        //   create-sub-items    create the store there, and its entries inside it;
        //   manage-permissions  break the store's inheritance and grant the readers (a grant on a store that still
        //                       inherits is stored and ignored: rights resolve at the governing scope, ADR 0183);
        //   read-content,       the rights it grants (read for every seeded reader, edit for Crypto Admin so the administrator can
        //   edit-content        re-seal), which the escalation cap lets it grant only while it holds them (ADR 0202);
        //                       edit-content is also what files an entry's sealed version.
        // Not edit-index-data, delete, move or annotate. It does widen the account's reach from the Administration folder
        // to the repository (the seeded Kristall archive, the manuals), which no narrower grant avoids: a store created
        // there inherits its rights from the root until its inheritance is broken, and breaking it needs them.
        if (seeded)
        {
            var clientId = configuration["CryptoDemo:ServiceAccount:ClientId"];
            var account = dbContext.ServiceAccounts.Local.Single(a => a.OpenIddictApplicationClientId == clientId);
            dbContext.AclEntries.Add(new AclEntry
            {
                Id = DemoId.For(provisioned.TenantId, "acl/repository/crypto-setup"),
                TenantId = provisioned.TenantId,
                DocumentId = provisioned.RepositoryId,
                ServiceAccountId = account.Id,
                CanSee = true,
                CanReadContent = true,
                CanEditContent = true,
                CanCreateSubItems = true,
                CanManagePermissions = true,
                CreatedAt = now,
            });
        }

        await dbContext.SaveChangesAsync();
    }

    // CryptoDemo:IdentityDomains (comma-separated): the additional identity-only domains this tenant's aliases
    // live on (ADR 1015/1294); declared by configuration, so verified. The administrator's own domain is declared
    // receiving as well at provisioning, and every identity domain is declared here too so an existing volume heals.
    private static async Task DeclareDomainsAsync(
        AlcifraDbContext dbContext, IConfiguration configuration, Guid tenantId, string adminEmail, DateTimeOffset now)
    {
        var adminDomain = KristallSamples.MailDomain(adminEmail);
        await DeclaredMailDomain.EnsureAsync(dbContext, tenantId, adminDomain, now, receiving: true);
        foreach (var domain in SeedPeople.Domains(configuration["CryptoDemo:IdentityDomains"]))
        {
            await DeclaredMailDomain.EnsureAsync(dbContext, tenantId, domain, now, receiving: false);
        }
    }

    // Confirmed identity aliases for the seeded accounts (ADR 1015, ADR 1039/1041, ADR 1294), so a reader
    // certificate naming another address of its holder binds under Strict binding. Sources, every alias's domain
    // declared as a verified identity domain above:
    // - CryptoDemo:AliasDomains, comma-separated: the domains these accounts USED to sign in with; each user gets
    //   <legacy local part>@<former domain> (admin → crypt, florian.hebel → florian, …).
    // - CryptoDemo:IdentityDomains: every seeded personal administrator gets <local part>@<domain> (the personal
    //   domains their reader certificates name), and CryptoDemo:Aliases:<local part> adds further addresses of ONE
    //   account. Both the new and the legacy local-part key are honoured, so older configuration keeps working.
    private static async Task AddAliasesAsync(
        AlcifraDbContext dbContext, IConfiguration configuration, Guid tenantId, string adminEmail,
        DateTimeOffset now, Func<string, Guid> idFor)
    {
        var domain = KristallSamples.MailDomain(adminEmail);
        var formerDomains = SeedPeople.Domains(configuration["CryptoDemo:AliasDomains"]);
        var identityDomains = SeedPeople.Domains(configuration["CryptoDemo:IdentityDomains"]);
        var personalLocalParts = SeedPeople.Administrators.Select(p => p.LocalPart).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var users = await dbContext.Users.IgnoreQueryFilters(["TenantFilter"])
            .Where(u => u.TenantId == tenantId && u.NormalizedEmail.EndsWith("@" + domain.ToUpperInvariant()))
            .ToListAsync();
        foreach (var user in users)
        {
            var localPart = user.Email[..user.Email.IndexOf('@')];
            var legacy = SeedPeople.LegacyLocalPart(localPart);
            var addresses = new List<string>();
            foreach (var former in formerDomains)
            {
                addresses.Add($"{legacy ?? localPart}@{former}");
            }

            foreach (var extra in SeedPeople.Domains(configuration[$"CryptoDemo:Aliases:{localPart}"]))
            {
                addresses.Add(extra);
            }

            if (legacy is not null && !string.Equals(legacy, localPart, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var extra in SeedPeople.Domains(configuration[$"CryptoDemo:Aliases:{legacy}"]))
                {
                    addresses.Add(extra);
                }
            }

            if (personalLocalParts.Contains(localPart))
            {
                foreach (var identityDomain in identityDomains)
                {
                    addresses.Add($"{localPart}@{identityDomain}");
                }
            }

            await SeedPeople.AddAliasesAsync(dbContext, tenantId, user, addresses, now, idFor);
        }
    }
}
