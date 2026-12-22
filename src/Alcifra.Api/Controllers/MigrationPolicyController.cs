using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Migration;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Whether this tenant accepts source-exporter migration operations (ADR 1231, slice 3). Its own small resource,
/// beside the tenant settings, because it is a security-sensitive opt-in an administrator turns on explicitly and
/// turns off when the migration is complete; every change is audited.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/migration-policy")]
[Authorize]
public class MigrationPolicyController(
    AlcifraDbContext dbContext,
    ICurrentTenantAccessor currentTenant,
    Documents.DocumentAccessService access,
    Concurrency.TenantVerbs tenants,
    IAuditRecorder audit) : ControllerBase
{
    public class MigrationPolicyResource : HypermediaResource
    {
        public bool Enabled { get; set; }

        public bool CanEdit { get; set; }
    }

    public class MigrationPolicyRequest
    {
        public bool? Enabled { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (!await access.CanAdministerModulesAsync(cancellationToken) || await TenantAsync(cancellationToken) is not { } tenant)
        {
            throw new MigrationAdministrationRefusedException();
        }

        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return Ok(ToResource(tenant, canEdit: true));
    }

    [HttpHead]
    public async Task<IActionResult> Head(CancellationToken cancellationToken)
    {
        if (!await access.CanAdministerModulesAsync(cancellationToken) || await TenantAsync(cancellationToken) is not { } tenant)
        {
            throw new MigrationAdministrationRefusedException();
        }

        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return NoContent();
    }

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] MigrationPolicyRequest request, CancellationToken cancellationToken)
    {
        if (!await access.CanAdministerModulesAsync(cancellationToken) || await TenantAsync(cancellationToken) is not { } tenant)
        {
            throw new MigrationAdministrationRefusedException();
        }

        if (request.Enabled is not { } enabled)
        {
            throw new MigrationPolicyInvalidException();
        }

        tenants.RequireIfMatch(Request);
        var before = tenant.MigrationEnabled;
        await tenants.MutateAsync(Request, tenant, apply: () =>
        {
            tenant.MigrationEnabled = enabled;
            return Task.CompletedTask;
        }, cancellationToken: cancellationToken);

        if (before != tenant.MigrationEnabled)
        {
            await audit.RecordAsync(
                AuditActions.MigrationPolicyUpdated, "Tenant", tenant.Id, tenant.Name,
                $"migrationEnabled {before.ToString().ToLowerInvariant()} → {tenant.MigrationEnabled.ToString().ToLowerInvariant()}",
                cancellationToken: cancellationToken);
        }

        Concurrency.ConcurrencyHeaders.EmitETag(Response, tenant);
        return Ok(ToResource(tenant, canEdit: true));
    }

    private Task<Tenant?> TenantAsync(CancellationToken cancellationToken) =>
        dbContext.Tenants.SingleOrDefaultAsync(t => t.Id == currentTenant.TenantId, cancellationToken);

    private static MigrationPolicyResource ToResource(Tenant tenant, bool canEdit) => new()
    {
        Enabled = tenant.MigrationEnabled,
        CanEdit = canEdit,
        Links = [new Link("self", "/api/migration-policy", "GET")],
    };
}
