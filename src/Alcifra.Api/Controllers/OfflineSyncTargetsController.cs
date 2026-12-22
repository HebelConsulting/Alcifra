using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Migration;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.OfflineSync;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The registered migration targets of the calling source-exporter service account (ADR 1242, slice 4): the
/// exporter reads them to find its target after a lost local checkpoint; incremental batches name the target id.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/offline-sync/targets")]
[Authorize]
public class OfflineSyncTargetsController(
    AlcifraDbContext dbContext,
    ICurrentTenantAccessor currentTenant,
    ICurrentServiceAccountAccessor currentServiceAccount,
    SourceExporterTargetStateService targetState) : ControllerBase
{
    public class SourceExporterTargetResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public Guid SourceExporterId { get; set; }

        public Guid SourceArchiveId { get; set; }

        public Guid SourceRootDocumentId { get; set; }

        public Guid TargetRootDocumentId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }

    public class SourceExporterTargetsListResource : HypermediaResource
    {
        public List<SourceExporterTargetResource> Targets { get; set; } = [];
    }

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] Guid? sourceArchiveId, [FromQuery] Guid? sourceRootDocumentId, CancellationToken cancellationToken) =>
        Ok(await BuildAsync(sourceArchiveId, sourceRootDocumentId, cancellationToken));

    [HttpHead]
    public async Task<IActionResult> Head(
        [FromQuery] Guid? sourceArchiveId, [FromQuery] Guid? sourceRootDocumentId, CancellationToken cancellationToken)
    {
        _ = await BuildAsync(sourceArchiveId, sourceRootDocumentId, cancellationToken);
        return NoContent();
    }

    [HttpGet("{targetId:guid}/state")]
    public async Task<IActionResult> State(Guid targetId, CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not { } tenantId || currentServiceAccount.ServiceAccountId is not { } serviceAccountId)
        {
            throw new MigrationExporterRefusedException("Only a source exporter service account can read its target state.");
        }

        return Ok(await targetState.GetAsync(targetId, tenantId, serviceAccountId, cancellationToken));
    }

    [HttpHead("{targetId:guid}/state")]
    public async Task<IActionResult> HeadState(Guid targetId, CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not { } tenantId || currentServiceAccount.ServiceAccountId is not { } serviceAccountId)
        {
            throw new MigrationExporterRefusedException("Only a source exporter service account can read its target state.");
        }

        _ = await targetState.GetAsync(targetId, tenantId, serviceAccountId, cancellationToken);
        return NoContent();
    }

    private async Task<SourceExporterTargetsListResource> BuildAsync(
        Guid? sourceArchiveId, Guid? sourceRootDocumentId, CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not { } tenantId || currentServiceAccount.ServiceAccountId is not { } serviceAccountId)
        {
            throw new MigrationExporterRefusedException("Only a source exporter service account can list its migration targets.");
        }

        var exporterIds = await dbContext.SourceExporters.AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.ServiceAccountId == serviceAccountId)
            .Select(e => e.Id).ToListAsync(cancellationToken);
        var query = dbContext.SourceExporterTargets.AsNoTracking()
            .Where(t => t.TenantId == tenantId && exporterIds.Contains(t.SourceExporterId));
        if (sourceArchiveId is { } archiveId)
        {
            query = query.Where(t => t.SourceArchiveId == archiveId);
        }

        if (sourceRootDocumentId is { } rootId)
        {
            query = query.Where(t => t.SourceRootDocumentId == rootId);
        }

        var rows = await query.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToListAsync(cancellationToken);
        return new SourceExporterTargetsListResource
        {
            Targets = [.. rows.Select(t => new SourceExporterTargetResource
            {
                Id = t.Id,
                SourceExporterId = t.SourceExporterId,
                SourceArchiveId = t.SourceArchiveId,
                SourceRootDocumentId = t.SourceRootDocumentId,
                TargetRootDocumentId = t.TargetRootDocumentId,
                CreatedAt = t.CreatedAt,
                Links =
                [
                    new Link("self", $"/api/offline-sync/targets?sourceRootDocumentId={t.SourceRootDocumentId}", "GET"),
                    new Link("state", $"/api/offline-sync/targets/{t.Id}/state", "GET"),
                ],
            })],
            Links =
            [
                new Link("self", "/api/offline-sync/targets", "GET"),
            ],
        };
    }
}
