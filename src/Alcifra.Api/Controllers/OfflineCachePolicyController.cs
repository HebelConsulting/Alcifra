using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Tenant;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// What the tenant allows desktop and phone apps' offline cache (#1742, owner decisions 2026-10-13; AlcifraMobile #5). One rel,
/// <c>offlineCachePolicy</c> on <c>/me</c>, the method says which action (ADR 0719): every user READS it, because the
/// an app offers only the allowed choices; a tenant administrator WRITES it with <c>PUT</c> and <c>If-Match</c>, which
/// the <c>canEdit</c> flag announces. Its own controller rather than a section of the tenant settings, which are
/// administrator-only and near the 1000-line limit.
/// </summary>
/// <remarks>The policy binds our apps, which honour what the server advertises; the server cannot enforce what a client
/// stores, and the manual says so rather than promising it.</remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/offline-cache-policy")]
[Authorize]
public class OfflineCachePolicyController(
    AlcifraDbContext dbContext,
    ICurrentTenantAccessor currentTenant,
    ICurrentUserAccessor currentUser,
    Documents.DocumentAccessService access,
    Concurrency.TenantVerbs tenants,
    IAuditRecorder audit) : ControllerBase
{
    public class OfflineCachePolicyResource : HypermediaResource
    {
        public bool Allowed { get; set; }

        public bool Notifications { get; set; }

        public bool OpenedDocuments { get; set; }

        public bool ChosenFolders { get; set; }

        /// <summary><c>UserChooses</c>, <c>Session</c> or <c>Document</c>.</summary>
        public string UnlockMode { get; set; } = string.Empty;

        /// <summary><c>UserChooses</c>, <c>KeepUpdated</c> or <c>RemoveWhenNewer</c>.</summary>
        public string RefreshMode { get; set; } = string.Empty;

        public int MaxUnlockedMinutes { get; set; }

        /// <summary>
        /// Whether an app may hold the PIN of the user's hardware key for a session (ADR 0931, ADR 1160): THIS tenant's
        /// own setting since the policy moved out of the Encryption Module — the module's per-tenant answer is retired
        /// and no longer consulted. Every sealed object is still decrypted by the key; this only spares retyping the
        /// PIN. It caps <see cref="UnlockMode"/>: false means a PIN for every decryption.
        /// </summary>
        public bool PinOncePerSession { get; set; }

        /// <summary>Whether this tenant allows offline write-back (ADR 1230); allowed by default.</summary>
        public bool WriteBackAllowed { get; set; }

        /// <summary>Whether the caller may change it (a tenant administrator).</summary>
        public bool CanEdit { get; set; }
    }

    public class OfflineCachePolicyRequest
    {
        public bool PinOncePerSession { get; set; }

        /// <summary>Offline write-back (ADR 1230); left out, the stored value stands for an older client.</summary>
        public bool? WriteBackAllowed { get; set; }

        public bool Allowed { get; set; }

        public bool Notifications { get; set; }

        public bool OpenedDocuments { get; set; }

        public bool ChosenFolders { get; set; }

        public string UnlockMode { get; set; } = string.Empty;

        public string RefreshMode { get; set; } = string.Empty;

        public int MaxUnlockedMinutes { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (await TenantAsync(cancellationToken) is not { } tenant || !await MayReadAsync(cancellationToken))
        {
            return Forbid();
        }

        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return Ok(ToResource(tenant, await CanEditAsync(cancellationToken), tenant.PinOncePerSession));
    }

    [HttpHead]
    public async Task<IActionResult> Head(CancellationToken cancellationToken)
    {
        if (await TenantAsync(cancellationToken) is not { } tenant || !await MayReadAsync(cancellationToken))
        {
            return Forbid();
        }

        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return NoContent();
    }

    /// <summary>The whole policy, as one PUT with the tag of the read that filled the form (ADRs 0794, 0872).</summary>
    [HttpPut]
    public async Task<IActionResult> Put([FromBody] OfflineCachePolicyRequest request, CancellationToken cancellationToken)
    {
        if (!await CanEditAsync(cancellationToken) || await TenantAsync(cancellationToken) is not { } tenant)
        {
            return Forbid();
        }

        tenants.RequireIfMatch(Request);   // 428 without: tracked means the whole chain (ADR 0878)
        if (!Enum.TryParse<OfflineCacheUnlockMode>(request.UnlockMode, ignoreCase: false, out var unlock) || !Enum.IsDefined(unlock)
            || !Enum.TryParse<OfflineCacheRefreshMode>(request.RefreshMode, ignoreCase: false, out var refresh) || !Enum.IsDefined(refresh)
            || request.MaxUnlockedMinutes is < 1 or > 1440)
        {
            throw new InvalidOfflineCachePolicyException();
        }

        var before = Describe(tenant);
        await tenants.MutateAsync(Request, tenant, apply: () =>
        {
            tenant.OfflineCacheAllowed = request.Allowed;
            tenant.OfflineCacheNotifications = request.Notifications;
            tenant.OfflineCacheOpenedDocuments = request.OpenedDocuments;
            tenant.OfflineCacheChosenFolders = request.ChosenFolders;
            tenant.OfflineCacheUnlockMode = unlock;
            tenant.OfflineCacheRefreshMode = refresh;
            tenant.OfflineCacheMaxUnlockedMinutes = request.MaxUnlockedMinutes;
            tenant.PinOncePerSession = request.PinOncePerSession;
            tenant.OfflineWriteBackAllowed = request.WriteBackAllowed ?? tenant.OfflineWriteBackAllowed;
            return Task.CompletedTask;
        }, cancellationToken: cancellationToken);

        if (Describe(tenant) is var after && after != before)
        {
            await audit.RecordAsync(AuditActions.TenantOfflineCachePolicyUpdated, "Tenant", tenant.Id, tenant.Name, $"{before} → {after}",
                cancellationToken: cancellationToken);
        }

        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return Ok(ToResource(tenant, canEdit: true, tenant.PinOncePerSession));
    }

    private Task<Tenant?> TenantAsync(CancellationToken cancellationToken) =>
        dbContext.Tenants.SingleOrDefaultAsync(t => t.Id == currentTenant.TenantId, cancellationToken);

    /// <summary>Every USER reads the policy (each app offers only what is allowed); a service account reads it only
    /// to write it, so the rel and the read carry the same condition (#2782).</summary>
    private async Task<bool> MayReadAsync(CancellationToken cancellationToken) =>
        currentUser.UserId is not null || await access.CanAdministerModulesAsync(cancellationToken);

    /// <summary>
    /// A tenant administrator, or a service account that administers modules — the same capability the certificate
    /// policy admits for the same reason (#2782): a ServiceAccount is NEVER a tenant administrator itself, and the
    /// kiosk's seeds sign in as setup accounts. The audit names whichever principal actually wrote.
    /// </summary>
    private Task<bool> CanEditAsync(CancellationToken cancellationToken) =>
        access.CanAdministerModulesAsync(cancellationToken);

    // The audit names what changed, in the policy's own words; nothing here is secret.
    private static string Describe(Tenant t) =>
        $"allowed={t.OfflineCacheAllowed}, notifications={t.OfflineCacheNotifications}, opened={t.OfflineCacheOpenedDocuments}, "
        + $"folders={t.OfflineCacheChosenFolders}, unlock={t.OfflineCacheUnlockMode}, refresh={t.OfflineCacheRefreshMode}, "
        + $"maxUnlockedMinutes={t.OfflineCacheMaxUnlockedMinutes}, pinOncePerSession={t.PinOncePerSession}, writeBackAllowed={t.OfflineWriteBackAllowed}";

    private static OfflineCachePolicyResource ToResource(Tenant t, bool canEdit, bool pinOncePerSession) => new()
    {
        PinOncePerSession = pinOncePerSession,
        WriteBackAllowed = t.OfflineWriteBackAllowed,
        Allowed = t.OfflineCacheAllowed,
        Notifications = t.OfflineCacheNotifications,
        OpenedDocuments = t.OfflineCacheOpenedDocuments,
        ChosenFolders = t.OfflineCacheChosenFolders,
        UnlockMode = t.OfflineCacheUnlockMode.ToString(),
        RefreshMode = t.OfflineCacheRefreshMode.ToString(),
        MaxUnlockedMinutes = t.OfflineCacheMaxUnlockedMinutes,
        CanEdit = canEdit,
        Links = [new Link("self", "/api/offline-cache-policy", "GET")],
    };
}
