using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Certificates;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors.Exceptions.Certificates;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Certificate enrolment's two tenant settings (ADR 0936): whether users enrol their own reader certificate, and the
/// repository or folder the "Reader certificates" folder is created under.
/// </summary>
/// <remarks>
/// <para>
/// <b>Their own resource, not a tenant-settings section, because of WHO sets them.</b> They were the Encryption Module's
/// settings, which the module-administration right sets: a tenant administrator, or a service account granted
/// <c>CanManageModules</c> (the kiosk's unattended setup account is one). The tenant settings are a tenant
/// administrator's alone and refuse every service account, so moving the values there would have taken the setup's
/// ability away. Stored as the tenant's own columns all the same.
/// </para>
/// <para>
/// Offered only while a module that licenses enrolment is active. <c>PUT</c> carries the whole intended value and the
/// tenant's tag as <c>If-Match</c>.
/// </para>
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/certificate-settings")]
[Authorize]
public class CertificateSettingsController(
    AlcifraDbContext dbContext,
    CertificateEnrolment enrolment,
    ICurrentTenantAccessor tenantAccessor,
    Concurrency.TenantVerbs tenants,
    IAuditRecorder audit) : ControllerBase
{
    public class CertificateSettingsResource : HypermediaResource
    {
        public bool SelfServiceEnabled { get; set; }
        public Guid? ParentFolderId { get; set; }

        // Its name, so a settings form shows the folder rather than an id; null when none is set or it is gone.
        public string? ParentFolderName { get; set; }

        // Whether certificates whose key is not attested to a trusted root are accepted (ADR 0963); default off.
        public bool UnattestedAllowed { get; set; }

        // Whether people may enrol their own offline-signing certificate (ADR 1230); separate from reader self-service and
        // off by default.
        public bool OfflineSigningSelfServiceEnabled { get; set; }

        // Stage 3 of the post-quantum reader retirement (#2738, ADR 1253): when true, software reader certificates without
        // an ML-KEM half stop being addressed by new seals; hardware-token readers are unaffected.
        public bool SoftwareCompositeOnly { get; set; }
    }

    public class UpdateCertificateSettingsRequest
    {
        public bool SelfServiceEnabled { get; set; }
        public Guid? ParentFolderId { get; set; }
        public bool UnattestedAllowed { get; set; }

        /// <summary>Offline-signing self-enrolment (ADR 1230); left out, the stored value stands for an older client.</summary>
        public bool? OfflineSigningSelfServiceEnabled { get; set; }

        /// <summary>Software-composite-only reader addressing (ADR 1253); left out, the stored value stands for an older client.</summary>
        public bool? SoftwareCompositeOnly { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var tenant = await AuthorizedTenantAsync(cancellationToken);
        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return Ok(await ResourceAsync(tenant, cancellationToken));
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead]
    public async Task<IActionResult> Head(CancellationToken cancellationToken)
    {
        Concurrency.ConcurrencyHeaders.EmitETag(Response, await AuthorizedTenantAsync(cancellationToken));
        return NoContent();
    }

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] UpdateCertificateSettingsRequest request, CancellationToken cancellationToken)
    {
        var tenant = await AuthorizedTenantAsync(cancellationToken);
        Concurrency.ConcurrencyHeaders.RequireIfMatch(Request);

        // The parent must be a live document of this tenant (the tenant filter scopes the lookup); a dangling id would
        // only surface later, as enrolment's "nowhere to file".
        if (request.ParentFolderId is { } parentId && !await dbContext.Documents.AnyAsync(d => d.Id == parentId, cancellationToken))
        {
            throw new CertificateParentFolderNotFoundException(parentId);
        }

        var wasUnattestedAllowed = tenant.CertificateUnattestedAllowed;
        var wasSoftwareCompositeOnly = tenant.CertificateSoftwareCompositeOnly;
        var before = $"self-service {OnOff(tenant.CertificateSelfServiceEnabled)}, offline-signing self-service {OnOff(tenant.CertificateOfflineSigningSelfServiceEnabled)}, parent {tenant.CertificateParentFolderId?.ToString() ?? "none"}, software-composite-only {OnOff(tenant.CertificateSoftwareCompositeOnly)}";
        var offlineSigningSelfService = request.OfflineSigningSelfServiceEnabled ?? tenant.CertificateOfflineSigningSelfServiceEnabled;
        var softwareCompositeOnly = request.SoftwareCompositeOnly ?? tenant.CertificateSoftwareCompositeOnly;
        await tenants.MutateAsync(Request, tenant,
            apply: () =>
            {
                tenant.CertificateSelfServiceEnabled = request.SelfServiceEnabled;
                tenant.CertificateOfflineSigningSelfServiceEnabled = offlineSigningSelfService;
                tenant.CertificateParentFolderId = request.ParentFolderId;
                tenant.CertificateUnattestedAllowed = request.UnattestedAllowed;
                tenant.CertificateSoftwareCompositeOnly = softwareCompositeOnly;
                return Task.CompletedTask;
            },
            afterCommit: async () =>
            {
                await audit.RecordAsync(AuditActions.TenantSettingsCertificatesUpdated, "Tenant", tenant.Id, tenant.Name,
                    $"{before} → self-service {OnOff(tenant.CertificateSelfServiceEnabled)}, offline-signing self-service {OnOff(tenant.CertificateOfflineSigningSelfServiceEnabled)}, parent {tenant.CertificateParentFolderId?.ToString() ?? "none"}, software-composite-only {OnOff(tenant.CertificateSoftwareCompositeOnly)}",
                    cancellationToken: cancellationToken);

                // Its own event (ADR 0963): admitting keys that may be software keys is a security decision an auditor looks for.
                if (wasUnattestedAllowed != tenant.CertificateUnattestedAllowed)
                {
                    await audit.RecordAsync(AuditActions.CertificateUnattestedChanged, "Tenant", tenant.Id, tenant.Name,
                        $"certificates without attestation {(tenant.CertificateUnattestedAllowed ? "allowed" : "refused")}", cancellationToken: cancellationToken);
                }

                // Its own event (ADR 1253): which software keys new seals are addressed to is a security decision too.
                if (wasSoftwareCompositeOnly != tenant.CertificateSoftwareCompositeOnly)
                {
                    await audit.RecordAsync(AuditActions.CertificateSoftwareCompositeChanged, "Tenant", tenant.Id, tenant.Name,
                        $"software reader addressing {(tenant.CertificateSoftwareCompositeOnly ? "composite-only" : "any key")}", cancellationToken: cancellationToken);
                }
            },
            cancellationToken: cancellationToken);

        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return Ok(await ResourceAsync(tenant, cancellationToken));
    }

    private async Task<Domain.Tenants.Tenant> AuthorizedTenantAsync(CancellationToken cancellationToken)
    {
        if (!await enrolment.CallerAdministersAsync(cancellationToken))
        {
            throw new CertificateSettingsNotYoursException();
        }

        return await dbContext.Tenants.SingleAsync(t => t.Id == tenantAccessor.TenantId, cancellationToken);
    }

    private static string OnOff(bool on) => on ? "on" : "off";

    private async Task<CertificateSettingsResource> ResourceAsync(Domain.Tenants.Tenant tenant, CancellationToken cancellationToken) => new()
    {
        SelfServiceEnabled = tenant.CertificateSelfServiceEnabled,
        ParentFolderId = tenant.CertificateParentFolderId,
        ParentFolderName = tenant.CertificateParentFolderId is { } id
            ? await dbContext.Documents.Where(d => d.Id == id).Select(d => d.Name).FirstOrDefaultAsync(cancellationToken)
            : null,
        UnattestedAllowed = tenant.CertificateUnattestedAllowed,
        OfflineSigningSelfServiceEnabled = tenant.CertificateOfflineSigningSelfServiceEnabled,
        SoftwareCompositeOnly = tenant.CertificateSoftwareCompositeOnly,
        Links = [new Link("self", "/api/certificate-settings", "GET")],
    };
}
