using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Alcifra.Api.Diagnostics;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Tenant;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Provisioning;

/// <summary>
/// The outcome of provisioning a tenant — includes the administrator's initial password, which is only
/// ever available here (it's stored hashed and never retrievable again).
/// </summary>
public sealed record ProvisionedTenant(
    Guid TenantId,
    string TenantName,
    Guid AdministratorId,
    string AdministratorEmail,
    string AdministratorPassword,
    Guid RepositoryId,
    string RepositoryName);

/// <summary>
/// Provisions a new tenant: the Tenant, its 3 well-known masks, a full-rights TenantAdministrator User, and
/// the tenant's first repository (a root Document with a full-rights AclEntry for that administrator). See
/// ADR "Tenant onboarding and platform-admin mechanism" and ADR "Document-scope authorization retrofit for
/// User, and tenant-administrator-driven onboarding" for why this is the one place full rights are granted
/// with no escalation cap. Extracted from TenantsController so both the HTTP endpoint and the Compose
/// demo-data seeder share the exact same (security-sensitive) logic rather than duplicating it — see ADR
/// "Compose demo-data seeding".
/// </summary>
public interface ITenantProvisioningService
{
    Task<ProvisionedTenant> ProvisionAsync(
        string name,
        string administratorEmail,
        string administratorDisplayName,
        string? repositoryName,
        string? administratorPassword,
        CancellationToken cancellationToken = default,
        Func<string, Guid>? idFor = null,
        DateTimeOffset? createdAt = null,
        string? recoveryCertificatePem = null);
}

public sealed class TenantProvisioningService : ITenantProvisioningService
{
    private readonly AlcifraDbContext _dbContext;
    private readonly IWellKnownMaskSeeder _wellKnownMaskSeeder;
    private readonly ISensitivityLabelSeeder _sensitivityLabelSeeder;
    private readonly IObjectStorageClient _objectStorage;
    private readonly PasswordHasher<User> _passwordHasher = new();

    private readonly Documents.PersonalRepositoryProvisioner _personalSpaces;
    private readonly ILogger<TenantProvisioningService> _logger;

    private readonly IOptions<Alcifra.Infrastructure.Diagnostics.ClientDiagnosticsOptions> _diagnostics;

    public TenantProvisioningService(AlcifraDbContext dbContext, IWellKnownMaskSeeder wellKnownMaskSeeder, ISensitivityLabelSeeder sensitivityLabelSeeder, IObjectStorageClient objectStorage, Documents.PersonalRepositoryProvisioner personalSpaces, IOptions<Alcifra.Infrastructure.Diagnostics.ClientDiagnosticsOptions> diagnostics, ILogger<TenantProvisioningService> logger)
    {
        _diagnostics = diagnostics;
        _personalSpaces = personalSpaces;
        _logger = logger;
        _dbContext = dbContext;
        _wellKnownMaskSeeder = wellKnownMaskSeeder;
        _sensitivityLabelSeeder = sensitivityLabelSeeder;
        _objectStorage = objectStorage;
    }

    /// <param name="administratorPassword">
    /// The administrator's initial password. When null a cryptographically random one is generated (the
    /// HTTP onboarding path — returned once in the response); the demo seeder passes an explicit one so the
    /// operator can log straight in.
    /// </param>
    public async Task<ProvisionedTenant> ProvisionAsync(
        string name,
        string administratorEmail,
        string administratorDisplayName,
        string? repositoryName,
        string? administratorPassword,
        CancellationToken cancellationToken = default,
        Func<string, Guid>? idFor = null,
        DateTimeOffset? createdAt = null,
        string? recoveryCertificatePem = null)
    {
        // createdAt rides along with idFor (#832, same reason as #781's ids): the demo tenant is torn down
        // and reseeded nightly, and a real-clock Created stamp made every reseed — and every manual capture —
        // produce a tenant "created" at whatever minute the process booted. Null everywhere else: a real
        // tenant's Created is genuinely the moment of this call.
        var at = createdAt ?? DateTimeOffset.UtcNow;

        // The recovery certificate a SETUP supplies at birth (ADR 1142, owner decision 2026-12-07): every new
        // installation comes with one, and the tenant administrator can replace it later. Validated by the same
        // rule the tenant settings door applies, so a bad certificate fails the creation rather than lying in wait
        // ("the organisation has no recovery certificate" is what every offline export says without one).
        var recoveryCertificate = recoveryCertificatePem is { Length: > 0 }
            ? Alcifra.Api.OfflineArchives.RecoveryCertificate.Validate(recoveryCertificatePem, at).CertificatePem
            : null;

        var tenant = new Tenant
        {
            // idFor (#781): a config-declared tenant (the demo) derives its ids from stable slugs, so a nightly
            // wipe-and-reseed produces the SAME archive rather than a new one wearing the same names. Every
            // client-visible identity (RFC 8474 MAILBOXID/EMAILID, DAV collections, UIDVALIDITY) rests on these
            // GUIDs. Null everywhere else — a real tenant keeps fresh ids, which is what lets a genuinely
            // purged-and-recreated folder read as recreated.
            Id = idFor?.Invoke("tenant") ?? Guid.NewGuid(),
            Name = name,
            Status = TenantStatus.Active,
            CreatedAt = at,
            OfflineExportRecoveryCertificatePem = recoveryCertificate,
            // The installation's default level (#2684, ADR 1146) — the kiosk sets Information so every demo tenant
            // collects client logs from birth; a tenant administrator changes each tenant's own level afterwards.
            ClientDiagnosticsLevel = ClientDiagnosticsLevels.FromName(_diagnostics.Value.DefaultLevel),
        };

        // Create the tenant's own object-storage bucket BEFORE the transaction, not inside it (#1226). Its id
        // is assigned above rather than by the database, so nothing here needs the row to exist first — and the
        // alternative is holding a Postgres transaction open across two network round-trips to object storage,
        // coupling every tenant creation to an external service's latency.
        //
        // That trade is the one CheckoutsController already made and wrote down: a rollback leaves an EMPTY
        // BUCKET for a tenant that does not exist, which is recoverable waste and is reused idempotently if the
        // same id is provisioned again — where a half-provisioned TENANT is not recoverable at all. It is also
        // still ordered before any blob could be written into it, which is what the original placement was for.
        //
        // A name already taken is refused BEFORE that, by asking the question the unique index asks (an active
        // tenant of this name, #1992): the common refusal then creates no bucket at all. It is a courtesy, not the
        // rule — two creations racing past it still meet the constraint below, and only that one leaves a bucket.
        if (await _dbContext.Tenants.AnyAsync(t => t.Name == name && t.Status == TenantStatus.Active, cancellationToken))
        {
            throw TenantNameConflictException.OnCreate();
        }

        await _objectStorage.EnsureTenantBucketAsync(tenant.Id, cancellationToken);
        await _objectStorage.SetBucketLifecycleAsync(tenant.Id, tenant.IncompleteUploadCleanupDays, cancellationToken);

        // ONE transaction for founding a tenant (#1226, ADR 0794). This committed THREE times — the tenant row,
        // the administrator, then the repository and its grant — so a failure between them left a tenant with
        // no administrator, or an administrator with no repository. Nobody can sign in to fix either, and the
        // tenant is the object every other invariant in the archive hangs off.
        //
        // Owned only when nothing is already in flight (ADR 0781), so a caller that provisions inside its own
        // transaction — the demo seeder does — has ours join theirs rather than throwing.
        var owned = _dbContext.Database.CurrentTransaction is null
            ? await _dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var transaction = owned;

        _dbContext.Tenants.Add(tenant);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Tenant.Name's existing partial unique index (WHERE Status = Active, ADR "Tenant name
            // uniqueness") — a real DB constraint, and the authority: the pre-check above only spares the bucket.
            throw TenantNameConflictException.OnCreate();
        }

        await _wellKnownMaskSeeder.EnsureWellKnownMasksAsync(tenant.Id, cancellationToken);
        // The default sensitivity labels (ADR "Configurable sensitivity labels + upload defaults").
        await _sensitivityLabelSeeder.EnsureDefaultLabelsAsync(tenant.Id, cancellationToken);

        var administrator = new User
        {
            Id = idFor?.Invoke("user/admin") ?? Guid.NewGuid(),
            TenantId = tenant.Id,
            Email = administratorEmail,
            DisplayName = administratorDisplayName,
            IsActive = true,
            ImapShowAllDocuments = tenant.ImapShowAllDocumentsDefault,
            CreatedAt = at,
        };
        // Every system right and the ACL bypass, from the one list a further administrator gets too (#1241).
        TenantAdministratorRights.GrantAll(administrator);

        // A SUPPLIED password is chosen, so the policy applies (#849) — `alcifra tenant create` passes one.
        // The generated fallback is 18 random bytes and passes trivially, so it is validated too rather than
        // excluded: an exception in the guard is a thing somebody later has to decide is still true.
        var password = administratorPassword ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        if (Alcifra.Application.Security.PasswordPolicy.Refusal(password) is { } refusal)
        {
            throw new Errors.Exceptions.Principals.PasswordRefusedException(refusal);
        }

        administrator.PasswordHash = _passwordHasher.HashPassword(administrator, password);

        _dbContext.Users.Add(administrator);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // (TenantId, NormalizedEmail)'s existing unique index — no app-level pre-check, same shape
            // ServiceAccount.Name/User.Email hit elsewhere.
            throw new AdministratorEmailConflictException();
        }

        // The tenant administrator is a user like any other, so their personal space is provisioned at creation
        // rather than on first sign-in (#634) — the first level is closed now, and My Documents is the only home
        // for their own content.
        await _personalSpaces.EnsureAsync(administrator.Id, tenant.Id, cancellationToken,
            idFor is null ? null : slug => idFor($"personal/admin/{slug}"), createdAt);

        var repository = new Document
        {
            Id = idFor?.Invoke("repository") ?? Guid.NewGuid(),
            TenantId = tenant.Id,
            ParentId = null,
            Name = repositoryName ?? tenant.Name,
            // A repository wears the Repository mask, in lockstep with ParentId == null (ADR 0627) — the same
            // rule RepositoriesController.Create already followed. This path did NOT, and the drift was
            // invisible on any long-lived installation: WellKnownMaskSeeder's backfill promotes Folder-masked
            // roots on startup, but it runs BEFORE this service creates them, so a repository born here wore
            // the wrong mask until the NEXT restart healed it. The one place that never gets a second start is
            // a freshly reset demo — which is why the kiosk showed a plain folder icon on its repository every
            // morning after the nightly `down -v`, and nowhere else did.
            MaskVersionId = await Documents.FolderMask.CurrentVersionIdAsync(
                _dbContext, tenant.Id, Domain.Masks.WellKnownMaskIds.Repository, cancellationToken) ?? Guid.Empty,
            CreatedByUserId = administrator.Id,
            CreatedAt = at,
        };

        _dbContext.Documents.Add(repository);

        // The repository provisioning creates is the tenant's standard one (ADR 0892) — where the installation files
        // what it brings, the manuals folder first among them.
        tenant.StandardRepositoryId = repository.Id;

        _dbContext.AclEntries.Add(new AclEntry
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            DocumentId = repository.Id,
            UserId = administrator.Id,
            CanSee = true,
            CanReadContent = true,
            CanEditContent = true,
            CanEditIndexData = true,
            CanDelete = true,
            CanCreateSubItems = true,
            CanManagePermissions = true,
            CreatedAt = at,
        });

        // No app-level pre-check needed for the repository's own name: it's a brand-new tenant, so no
        // sibling can exist yet to conflict with.
        await _dbContext.SaveChangesAsync(cancellationToken);

        // The folders the core holds for the tenant's administrators (ADR 1066), the moment the standard repository
        // exists whose author creates them; a tenant made while the service runs no longer waits for the next start.
        await AdministrationFolders.EnsureAsync(_dbContext, tenant.Id, _logger, cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return new ProvisionedTenant(
            tenant.Id,
            tenant.Name,
            administrator.Id,
            administrator.Email,
            password,
            repository.Id,
            repository.Name);
    }
}
