using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.IntegrationTests;

// A module that declares a CORE mask in ProjectedMasks gets read access to that mask's documents for the tenant
// (ABI 2.7, ADR 1175; #2826): the e-invoice mask is the worked case — no grant, yet the module sees the invoice.
public class ModuleProjectedMaskAccessTests
{
    private sealed class ProjectingModule : IIndustryModule
    {
        public string ModuleId => "projecting";
        public string DisplayName => "Projecting";
        public int AbiMajorVersion => ModuleAbiVersion.Major;
        public int AbiMinorVersion => ModuleAbiVersion.Minor;
        public string LicenseVerifyKeyPem => string.Empty;
        public IReadOnlyList<ModuleMaskSeed> Masks { get; } = [];
        public IReadOnlyList<Guid> ProjectedMasks { get; } = [WellKnownMaskIds.EInvoice];
        public void ConfigureServices(IServiceCollection services) { }
    }

    private static AlcifraDbContext Context(SqliteConnection connection, Guid? tenantId = null) =>
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection).Options,
            new CurrentTenantAccessor { TenantId = tenantId });

    [Fact]
    public async Task A_declared_projected_core_mask_is_readable_without_any_grant_and_is_not_an_own_mask()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        Guid tenantId, userId, documentId;
        using (var setup = Context(connection))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        using (var db = Context(connection))
        {
            tenantId = Guid.NewGuid();
            userId = Guid.NewGuid();
            documentId = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "T", CreatedAt = DateTimeOffset.UtcNow });
            db.Users.Add(new User { Id = userId, TenantId = tenantId, Email = "u@example.com", DisplayName = "U", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        using var context = Context(connection, tenantId);
        var maskVersionId = Guid.NewGuid();
        context.Masks.Add(new Mask { Id = WellKnownMaskIds.EInvoice, TenantId = tenantId, CreatedAt = DateTimeOffset.UtcNow });
        context.MaskVersions.Add(new MaskVersion { Id = maskVersionId, TenantId = tenantId, MaskId = WellKnownMaskIds.EInvoice, Name = "Electronic invoice", CreatedAt = DateTimeOffset.UtcNow });
        context.Documents.Add(new Document { Id = documentId, TenantId = tenantId, Name = "invoice.pdf", MaskVersionId = maskVersionId, CreatedByUserId = userId, CreatedAt = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();
        var principal = await ModulePrincipal.EnsureAsync(context, "projecting", "Projecting", tenantId, CancellationToken.None);
        var rights = new EffectiveRightsCalculator(context);

        // Without the projected declaration the module holds no grant: the document is invisible.
        var hidden = await ModuleReach.ForPrincipalAsync(context, rights, new HashSet<Guid>(), principal.Id, [documentId], CancellationToken.None);
        Assert.False(hidden.TryGetValue(documentId, out var none) && none.CanSee);

        // With it, the e-invoice is readable — while the declared masks keep own and projected apart.
        var visible = await ModuleReach.ForPrincipalAsync(context, rights, new HashSet<Guid>(), principal.Id, [documentId], CancellationToken.None,
            new HashSet<Guid> { WellKnownMaskIds.EInvoice });
        Assert.True(visible.TryGetValue(documentId, out var read) && read.CanSee);

        var declarations = new ModuleMaskDeclarations([new ModuleLoader.LoadedModule(new ProjectingModule(), "test://projecting")]);
        Assert.Contains(WellKnownMaskIds.EInvoice, declarations.ProjectedMasksOf("projecting"));
        Assert.Empty(declarations.MasksOf("projecting"));
    }
}
