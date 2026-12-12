using Microsoft.Extensions.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.IntegrationTests;

// Which certificates a reader is addressed by, asked of the Module (ADR 0842, #1424).
//
// THE SEMANTIC UNDER TEST IS null-versus-empty, and it is the whole reason this class exists rather than a
// method returning a list. Null means no active module declares the capability, so the core resolves
// certificates the way it always did. Empty means a module ANSWERED and this reader has none — and the read is
// then refused rather than served plaintext (ADR 0825).
//
// Collapsing the two would make an unlicensed module indistinguishable from a reader who never enrolled, which
// is one of the four refusals ADR 0842 requires to stay apart — and the one whose fix is "file the licence".
public class ModuleReaderCertificatesTests
{
    /// <summary>A module that DECLARES the capability — so being skipped can only be the activation gate.</summary>
    private sealed class EnrollingModule : IIndustryModule
    {
        public Func<ReaderCertificateContext, Task<IReadOnlyList<ReaderCertificate>>>? ReaderCertificates =>
            _ => Task.FromResult<IReadOnlyList<ReaderCertificate>>(
                [new ReaderCertificate("-----BEGIN CERTIFICATE-----", "card", DateTimeOffset.MaxValue)]);

        public string ModuleId => "enc";
        public string DisplayName => "Encryption";
        public int AbiMajorVersion => ModuleAbiVersion.Major;
        public int AbiMinorVersion => ModuleAbiVersion.Minor;
        public string LicenseVerifyKeyPem => string.Empty;
        public IReadOnlyList<ModuleMaskSeed> Masks => [];
        public void ConfigureServices(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { }
    }

    private static AlcifraDbContext Context(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection).Options,
            new CurrentTenantAccessor());

    private static async Task<AlcifraDbContext> FreshAsync()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var context = Context(connection);
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    [Fact]
    public async Task Without_a_module_declaring_the_capability_the_core_registry_answers()
    {
        await using var db = await FreshAsync();
        var services = new StubServices();

        var answer = await new ModuleReaderCertificates(
            db, services, NullLogger<ModuleReaderCertificates>.Instance).ForAsync(Guid.NewGuid());

        Assert.Equal(ReaderCertificateOutcome.Registry, answer.Outcome);   // #1970 slice 4
        Assert.Empty(answer.Certificates);
    }

    [Fact]
    public async Task A_module_that_declares_it_but_is_NOT_ACTIVE_answers_EMPTY_so_the_read_is_refused()
    {
        // The licence case, and the one that must not look like "no module". The tenant is in an enveloping
        // mode and nothing can envelope — that is a refusal, not a fallback to a weaker path.
        await using var db = await FreshAsync();
        var module = new EnrollingModule();
        var services = new StubServices
        {
            Modules = [new ModuleLoader.LoadedModule(module, "test://enc")],
        };

        var answer = await new ModuleReaderCertificates(
            db, services, NullLogger<ModuleReaderCertificates>.Instance).ForAsync(Guid.NewGuid());

        // LicenceLapsed, not a bare empty set: ADR 0859 keeps this apart from "the reader has none",
        // because filing a licence is a tenant administrator's act and registering a certificate is not.
        Assert.Equal(ReaderCertificateOutcome.LicenceLapsed, answer.Outcome);
        Assert.Empty(answer.Certificates);
    }

    // ADR 0890 narrows ADR 0859: an inactive module is a LAPSED LICENCE only where the tenant's mode delivers
    // envelopes. Elsewhere the module has nothing to say about the tenant, and the core's registry answers (#1970
    // slice 4) — or loading the Encryption Module for one tenant would silently end the readers' certificates on every
    // other (the kiosk's public demo beside its Crypto tenant).
    [Theory]
    [InlineData("Storage", ReaderCertificateOutcome.Registry)]
    [InlineData("None", ReaderCertificateOutcome.Registry)]
    [InlineData("Strict", ReaderCertificateOutcome.LicenceLapsed)]
    [InlineData("StrictRehearsal", ReaderCertificateOutcome.LicenceLapsed)]
    [InlineData("SealedDeliveryPermissive", ReaderCertificateOutcome.LicenceLapsed)]
    public async Task An_inactive_module_is_a_lapsed_licence_only_where_the_tenant_delivers_envelopes(
        string mode, ReaderCertificateOutcome expected)
    {
        await using var db = await FreshAsync();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(new Alcifra.Domain.Tenants.Tenant { Id = tenantId, Name = "Demo", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Encryption:Modes:Demo"] = mode })
            .Build();
        var services = new StubServices
        {
            Modules = [new ModuleLoader.LoadedModule(new EnrollingModule(), "test://enc")],
            Tenant = new CurrentTenantAccessor { TenantId = tenantId },
            Modes = new Alcifra.Infrastructure.Encryption.EncryptionModes(configuration),
        };

        var answer = await new ModuleReaderCertificates(
            db, services, NullLogger<ModuleReaderCertificates>.Instance).ForAsync(Guid.NewGuid());

        Assert.Equal(expected, answer.Outcome);
        Assert.Empty(answer.Certificates);

        // And the consequence the narrowing exists for: on a non-enveloping tenant the registry spoke, not the module.
        Assert.Equal(expected != ReaderCertificateOutcome.Registry, ReaderCertificateSource.Resolve(answer).AnsweredByModule);
    }

    // #2767: the module's per-person certificate answer is /me's answer — ONE source (ADR 0842, ADR 1021). The facade
    // read the registry directly, so a messenger sender could seal to a set /me never answered; an ACTIVE module's
    // certificates are what the facade must return, exactly what a strict-tier read is served.
    [Fact]
    public async Task The_facade_answers_an_active_modules_certificates_not_the_registry_alone()
    {
        var tenantId = Guid.NewGuid();
        var (connection, db) = await FreshForAsync(tenantId);
        await using var keepAlive = db;
        db.Tenants.Add(new Alcifra.Domain.Tenants.Tenant { Id = tenantId, Name = "Demo", CreatedAt = DateTimeOffset.UtcNow });
        db.ModuleActivations.Add(new Alcifra.Domain.Modules.ModuleActivation
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ModuleId = "enc",
            ActivatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var services = new StubServices
        {
            Modules = [new ModuleLoader.LoadedModule(new EnrollingModule(), "test://enc")],
            Tenant = new CurrentTenantAccessor { TenantId = tenantId },
        };
        services.Readers = new ModuleReaderCertificates(db, services, NullLogger<ModuleReaderCertificates>.Instance);
        var facade = new ModuleArchiveFacade(db, new SignedInUser(Guid.NewGuid()), new NoServiceAccount(), services: services);

        var certificates = await facade.GetUserCertificatesAsync(Guid.NewGuid());

        Assert.Equal("card", Assert.Single(certificates).Label);   // the module's answer, which the registry never held
    }

    // And the refusal travels with the same source: an enveloping tenant with no ACTIVE module refuses the per-person
    // answer exactly as /me does — never the registry's empty list (ADR 0859, core #2767).
    [Fact]
    public async Task The_facade_refuses_where_me_refuses_instead_of_answering_the_registry_alone()
    {
        var tenantId = Guid.NewGuid();
        var (connection, db) = await FreshForAsync(tenantId);
        await using var keepAlive = db;
        db.Tenants.Add(new Alcifra.Domain.Tenants.Tenant { Id = tenantId, Name = "Demo", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Encryption:Modes:Demo"] = "Strict" })
            .Build();
        var services = new StubServices
        {
            Modules = [new ModuleLoader.LoadedModule(new EnrollingModule(), "test://enc")],
            Tenant = new CurrentTenantAccessor { TenantId = tenantId },
            Modes = new Alcifra.Infrastructure.Encryption.EncryptionModes(configuration),
        };
        services.Readers = new ModuleReaderCertificates(db, services, NullLogger<ModuleReaderCertificates>.Instance);
        var facade = new ModuleArchiveFacade(db, new SignedInUser(Guid.NewGuid()), new NoServiceAccount(), services: services);

        var refusal = await Assert.ThrowsAsync<ModuleReaderCertificatesUnavailableException>(
            () => facade.GetUserCertificatesAsync(Guid.NewGuid()));
        Assert.Equal(ReaderCertificateOutcome.LicenceLapsed, refusal.Outcome);
    }

    private sealed class SignedInUser(Guid userId) : Alcifra.Application.Abstractions.ICurrentUserAccessor
    {
        public Guid? UserId { get; } = userId;
    }

    private sealed class NoServiceAccount : Alcifra.Application.Abstractions.ICurrentServiceAccountAccessor
    {
        public Guid? ServiceAccountId => null;
    }

    // A context whose ambient tenant IS the one under test: the activation check reads the tenant filter.
    private static async Task<(SqliteConnection Connection, AlcifraDbContext Db)> FreshForAsync(Guid tenantId)
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var db = new AlcifraDbContext(
            new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection).Options,
            new CurrentTenantAccessor { TenantId = tenantId });
        await db.Database.EnsureCreatedAsync();
        return (connection, db);
    }

    /// <summary>The host provider, reduced to what this seam actually resolves from it.</summary>
    private sealed class StubServices : IServiceProvider
    {
        public IReadOnlyList<ModuleLoader.LoadedModule> Modules { get; init; } = [];

        public CurrentTenantAccessor? Tenant { get; init; }

        public Alcifra.Infrastructure.Encryption.EncryptionModes? Modes { get; init; }

        /// <summary>The reader-certificate question, offered to the facade exactly as the host provider does.</summary>
        public ModuleReaderCertificates? Readers { get; set; }

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IReadOnlyList<ModuleLoader.LoadedModule>) ? Modules
            : serviceType == typeof(Alcifra.Application.Abstractions.ICurrentTenantAccessor) ? Tenant
            : serviceType == typeof(Alcifra.Infrastructure.Encryption.EncryptionModes) ? Modes
            : serviceType == typeof(ModuleReaderCertificates) ? Readers
            : null;
    }
}
