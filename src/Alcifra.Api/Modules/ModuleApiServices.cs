using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Api.Modules;

/// <summary>
/// The host-side implementations of the ABI's controller-facing seams (ADR 0737): thin adapters over the
/// same services core controllers use, so a module's answer can never diverge from a core one.
/// </summary>
public static class ModuleApiServices
{
    /// <summary>Registers the per-request adapters a module controller injects.</summary>
    public static IServiceCollection AddModuleApiSeams(this IServiceCollection services)
    {
        services.AddScoped<IModuleCallerContext, ModuleCallerContext>();
        services.AddSingleton<AnonymousRequestLimiter>();   // ABI 1.28: anonymous module prefixes (ADR 1038)
        services.AddScoped<IModuleDocumentRights, ModuleDocumentRights>();
        // The identity a protocol request authenticated as (ABI 1.7, ADR 0898): the middleware sets it, a module
        // controller reads it through the ABI interface.
        services.AddScoped<ModuleCredentialContext>();
        services.AddScoped<IModuleCredentialContext>(sp => sp.GetRequiredService<ModuleCredentialContext>());

        // Not an ABI seam — the host's own, invoked by the protocol surfaces rather than by a module
        // (ADR 0810). Registered here because it lives and dies with the module machinery beside it.
        services.AddScoped<ProtocolReadRefreshRunner>();

        // Records whether a module's on-demand sources are refreshing, and tells the tenant's admins when one
        // stops (ADR 0811). Invoked from both hook paths — the protocol read and the client-triggered open.
        services.AddScoped<ModuleContentHealthRecorder>();

        // Files Alcifra's own manual and the manual a module ships in its package (ABI 1.5, ADR 0891).
        services.AddScoped<Alcifra.Api.Manuals.ManualFiler>();
        // ABI 1.18 (ADR 0937): what loaded modules declare on their masks (content segment, exemptions, personal-space
        // folders), the facade's purge-at-once through the recycle bin's purger, and the personal-space folders. The
        // declarations are first resolved by the startup provisioning, so a bad one stops the start.
        services.AddSingleton<IModuleMaskDeclarations>(sp => new Alcifra.Infrastructure.Modules.ModuleMaskDeclarations(
            sp.GetRequiredService<IReadOnlyList<Alcifra.Infrastructure.Modules.ModuleLoader.LoadedModule>>()));
        services.AddScoped<IModuleDocumentPurger, Alcifra.Api.Documents.ModuleDocumentPurger>();
        services.AddScoped<Alcifra.Api.Documents.ModulePersonalFolders>();
        // Certificate enrolment, owned by the core and offered while a module licenses it (ADR 0936).
        services.AddScoped<Alcifra.Api.Certificates.CertificateEnrolment>();
        services.AddScoped<Alcifra.Api.Certificates.CertificateRevocation>();
        // A certificate's attestation, proven on request (ADR 1134): the controller cannot be built without it —
        // unregistered, EVERY /api/certificates request answered 500 (main was red after #2624).
        services.AddScoped<Alcifra.Api.Certificates.CertificateAttestationReport>();
        // Attested enrolment (ADR 0963): the decision on a key's evidence, and the trusted roots' verb contract.
        services.AddSingleton<Alcifra.Api.Certificates.CertificatePossessionChallenge>();
        services.AddSingleton<Alcifra.Api.Certificates.CertificateSigningChallenge>();
        services.AddSingleton<Alcifra.Api.Certificates.CertificateAppAttestChallenge>();
        services.AddScoped<Alcifra.Api.Certificates.EnrolmentAttestation>();
        services.AddScoped<Alcifra.Api.OfflineSync.OfflineSigningVerifier>();
        services.AddScoped<Alcifra.Api.OfflineSync.SourceExporterBatchVerifier>();
        services.AddScoped<Alcifra.Api.OfflineSync.MigrationTargetGuard>();
        services.AddScoped<Alcifra.Api.OfflineSync.SourceExporterScope>();
        services.AddScoped<Alcifra.Api.OfflineSync.SourceExporterAccessGrant>();
        services.AddScoped<Alcifra.Api.OfflineSync.SourceExporterTargetRegistrar>();
        services.AddScoped<Alcifra.Api.OfflineSync.SourceExporterTargetStateService>();
        services.AddScoped<Alcifra.Api.OfflineSync.MigrationOperationApplier>();
        services.AddScoped<Alcifra.Api.OfflineSync.IncrementalEntityApplier>();
        services.AddScoped<Alcifra.Api.OfflineSync.IncrementalMigrationApplier>();
        services.AddScoped<Alcifra.Api.Documents.TypedCardCreationOperation>();
        services.AddScoped<Alcifra.Api.OfflineSync.OfflineSyncItemApplier>();
        services.AddScoped<Alcifra.Api.OfflineSync.OfflineSyncItemExecutor>();
        services.AddScoped<Alcifra.Api.OfflineSync.OfflineSyncBatchService>();
        services.AddScoped<Alcifra.Api.OfflineSync.OfflinePendingBatchService>();
        services.AddScoped<Alcifra.Api.OfflineSync.OfflineSealAudienceService>();
        services.AddScoped<Alcifra.Api.Concurrency.TrustedAttestationRootVerbs>();
        // A module's ephemeral event over the live hub, never stored (ABI 1.25, ADR 0957).
        services.AddScoped<IModuleLiveEvents, Alcifra.Api.Realtime.ModuleLiveEventSender>();
        return services;
    }
}

internal sealed class ModuleCallerContext(DocumentAccessService access, ICurrentTenantAccessor tenant, AlcifraDbContext dbContext, IConfiguration configuration) : IModuleCallerContext
{
    // A module route is tenant-scoped by construction: the activation gate has already refused any request
    // with no resolvable tenant, so an empty accessor here is a programming error, not a caller state.
    public Guid TenantId => tenant.TenantId
        ?? throw new InvalidOperationException("A module endpoint was reached with no ambient tenant — the activation gate must run first.");

    public Guid? UserId => access.GetCallerIdentity().UserId;

    public Guid? ServiceAccountId => access.GetCallerIdentity().ServiceAccountId;

    public Task<bool> IsTenantAdminAsync(CancellationToken cancellationToken = default) =>
        access.IsTenantAdminAsync(cancellationToken);

    public Task<bool> CanAdministerModulesAsync(CancellationToken cancellationToken = default) =>
        access.CanAdministerModulesAsync(cancellationToken);

    public async Task<bool> TenantEncryptsAtRestAsync(CancellationToken cancellationToken = default)
    {
        var name = await dbContext.Tenants.Where(t => t.Id == TenantId).Select(t => t.Name).SingleOrDefaultAsync(cancellationToken);
        return name is not null && new Alcifra.Infrastructure.Encryption.EncryptionModes(configuration).WrapsAtRest(name);
    }

    public async Task<ModuleCallerIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default)
    {
        // The human-readable half of the accessors above (ABI 0.2, #1014): a user has both halves, a
        // service account a name only. The tenant query filter scopes both lookups already.
        if (UserId is { } userId)
        {
            return await dbContext.Users
                .Where(u => u.Id == userId)
                .Select(u => new ModuleCallerIdentity(u.DisplayName, u.Email))
                .SingleOrDefaultAsync(cancellationToken);
        }

        if (ServiceAccountId is { } serviceAccountId)
        {
            return await dbContext.ServiceAccounts
                .Where(a => a.Id == serviceAccountId)
                .Select(a => new ModuleCallerIdentity(a.Name, null))
                .SingleOrDefaultAsync(cancellationToken);
        }

        return null;
    }
}

internal sealed class ModuleDocumentRights(DocumentAccessService access, AlcifraDbContext dbContext) : IModuleDocumentRights
{
    public async Task<ModuleDocumentRightsAnswer> GetAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        // The ABI promises all-false for a document that does not exist (in this tenant). The core
        // calculator alone cannot keep that promise: the tenant-admin bypass short-circuits to full rights
        // BEFORE the document is resolved, so an admin asking about a ghost id would read all-true — and a
        // module reasoning from rights on a ghost is exactly the trap the promise exists to close.
        if (!await dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return new ModuleDocumentRightsAnswer(false, false, false, false, false, false, false, false, false);
        }

        var r = await access.GetCallerRightsAsync(documentId, cancellationToken);
        return new ModuleDocumentRightsAnswer(
            r.CanSee, r.CanReadContent, r.CanEditContent, r.CanEditIndexData,
            r.CanCreateSubItems, r.CanDelete, r.CanManagePermissions, r.CanMove, r.CanAnnotate);
    }
}
