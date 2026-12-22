using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.SourceExporters;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.Pagination;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.SourceExporters;
using Alcifra.Infrastructure.Certificates;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Source-exporter identities (ADR 1231, slice 1): the trusted signing certificates a migration or export
/// service presents to the installation. A source exporter is deliberately NOT a reader certificate — it
/// signs archive covers and batch-sync batches and never receives envelopes — so it has its own registry,
/// its own service account (active, with <c>CanImport</c>) and its own lifecycle.
/// </summary>
/// <remarks>
/// Gated on <c>CanManageServiceAccounts</c>, the same administration right that governs the service accounts
/// an exporter acts as. <c>alcifra exporter …</c> follows the root's <c>sourceExporters</c> rel and the links
/// these resources advertise; there is no client UI in slice 1.
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/source-exporters")]
[Authorize]
public class SourceExportersController : ControllerBase
{
    private const string Collection = "/api/source-exporters";

    private readonly AlcifraDbContext _dbContext;
    private readonly ICurrentTenantAccessor _currentTenantAccessor;
    private readonly ICurrentServiceAccountAccessor _currentServiceAccountAccessor;
    private readonly ICurrentUserAccessor _currentUserAccessor;
    private readonly IUserSystemRightsResolver _userSystemRights;
    private readonly IAuditRecorder _audit;
    private readonly TimeProvider _time;
    private readonly Concurrency.SourceExporterVerbs _exporters;
    private readonly ILogger<SourceExportersController> _logger;

    public SourceExportersController(
        AlcifraDbContext dbContext,
        ICurrentTenantAccessor currentTenantAccessor,
        ICurrentServiceAccountAccessor currentServiceAccountAccessor,
        ICurrentUserAccessor currentUserAccessor,
        IUserSystemRightsResolver userSystemRights,
        IAuditRecorder audit,
        TimeProvider time,
        Concurrency.SourceExporterVerbs exporters,
        ILogger<SourceExportersController> logger)
    {
        _dbContext = dbContext;
        _currentTenantAccessor = currentTenantAccessor;
        _currentServiceAccountAccessor = currentServiceAccountAccessor;
        _currentUserAccessor = currentUserAccessor;
        _userSystemRights = userSystemRights;
        _audit = audit;
        _time = time;
        _exporters = exporters;
        _logger = logger;
    }

    // Plain mutable classes, not records — XmlSerializer (ADRs 0189/0190).
    public class SourceExporterResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string SourceSystem { get; set; } = string.Empty;

        public Guid ServiceAccountId { get; set; }

        public string ServiceAccountName { get; set; } = string.Empty;

        public string CertificateThumbprint { get; set; } = string.Empty;

        public string CertificateSerial { get; set; } = string.Empty;

        public string CertificatePem { get; set; } = string.Empty;

        public DateTimeOffset NotBefore { get; set; }

        public DateTimeOffset NotAfter { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        [System.Xml.Serialization.XmlElement(IsNullable = true)]
        public Guid? CreatedByUserId { get; set; }

        [System.Xml.Serialization.XmlElement(IsNullable = true)]
        public Guid? CreatedByServiceAccountId { get; set; }

        [System.Xml.Serialization.XmlElement(IsNullable = true)]
        public DateTimeOffset? RevokedAt { get; set; }

        [System.Xml.Serialization.XmlElement(IsNullable = true)]
        public string? RevocationReason { get; set; }

        [System.Xml.Serialization.XmlElement(IsNullable = true)]
        public Guid? RevokedByUserId { get; set; }

        [System.Xml.Serialization.XmlElement(IsNullable = true)]
        public Guid? RevokedByServiceAccountId { get; set; }

        /// <summary>Whether the caller may revoke this registration now — the server's answer (ADR 0719).</summary>
        public bool CanRevoke { get; set; }
    }

    public class SourceExportersListResource : HypermediaResource
    {
        public List<SourceExporterResource> SourceExporters { get; set; } = [];
    }

    public class RegisterSourceExporterRequest
    {
        public string Name { get; set; } = string.Empty;

        public string SourceSystem { get; set; } = string.Empty;

        public Guid ServiceAccountId { get; set; }

        public string CertificatePem { get; set; } = string.Empty;
    }

    public class RevokeSourceExporterRequest
    {
        public string? Reason { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? cursor, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        Require(caller);

        var pageSize = PageSize.Resolve(limit);
        var query = _dbContext.SourceExporters.AsQueryable();

        if (Cursor.TryDecode(cursor, out var cursorCreatedAt, out var cursorId))
        {
            query = query.Where(e => e.CreatedAt > cursorCreatedAt
                || (e.CreatedAt == cursorCreatedAt && e.Id > cursorId));
        }

        var fetched = await query.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .Take(pageSize + 1).ToListAsync(cancellationToken);
        var (page, hasMore) = Cursor.Split(fetched, pageSize);
        var serviceAccountNames = await ServiceAccountNamesAsync(page, cancellationToken);

        var links = new List<Link>
        {
            new("self", Url.Action(nameof(List), new { cursor, limit = pageSize })!, "GET"),
            new("register", Collection, "POST"),
        };

        if (hasMore)
        {
            var nextCursor = Cursor.Encode(page[^1].CreatedAt, page[^1].Id);
            links.Add(new Link("next", Url.Action(nameof(List), new { cursor = nextCursor, limit = pageSize })!, "GET"));
        }

        return Ok(new SourceExportersListResource
        {
            SourceExporters = [.. page.Select(e => Resource(e, serviceAccountNames.GetValueOrDefault(e.ServiceAccountId, string.Empty), caller))],
            Links = links,
        });
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead]
    public async Task<IActionResult> HeadList(CancellationToken cancellationToken)
    {
        Require(await CallerAsync(cancellationToken));
        return NoContent();
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        Require(caller);
        var exporter = await FindAsync(id, cancellationToken);
        var serviceAccountNames = await ServiceAccountNamesAsync([exporter], cancellationToken);

        _exporters.EmitETag(Response, exporter);
        return Ok(Resource(exporter, serviceAccountNames.GetValueOrDefault(exporter.ServiceAccountId, string.Empty), caller));
    }

    [HttpHead("{id:guid}")]
    public async Task<IActionResult> Head(Guid id, CancellationToken cancellationToken)
    {
        Require(await CallerAsync(cancellationToken));
        var exporter = await FindAsync(id, cancellationToken);

        _exporters.EmitETag(Response, exporter);
        return NoContent();
    }

    /// <summary>
    /// Registers a trusted source-exporter signing certificate and binds it to an active service account that
    /// may import. The certificate is public-only, end-entity, valid now and signing-only (DigitalSignature, no
    /// envelope usage) — validated BEFORE anything is written.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Register(
        [FromBody] RegisterSourceExporterRequest request, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        Require(caller);

        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length is 0 or > 200)
        {
            throw new SourceExporterNameInvalidException();
        }

        var sourceSystem = (request.SourceSystem ?? string.Empty).Trim().ToLowerInvariant();
        if (sourceSystem.Length is 0 or > 100
            || !char.IsAsciiLetterOrDigit(sourceSystem[0])
            || sourceSystem.Any(c => c != '-' && !char.IsAsciiLetterOrDigit(c)))
        {
            throw new SourceExporterSourceSystemInvalidException(request.SourceSystem ?? string.Empty);
        }

        var serviceAccount = await _dbContext.ServiceAccounts.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == request.ServiceAccountId, cancellationToken);
        if (serviceAccount is null)
        {
            throw SourceExporterServiceAccountRefusedException.Missing(request.ServiceAccountId);
        }

        if (!serviceAccount.IsActive)
        {
            throw SourceExporterServiceAccountRefusedException.Inactive(serviceAccount.Name);
        }

        if (!serviceAccount.CanImport)
        {
            throw SourceExporterServiceAccountRefusedException.CannotImport(serviceAccount.Name);
        }

        var now = _time.GetUtcNow();
        var checkedCertificate = EnrolmentPolicy.CheckSourceExporter(request.CertificatePem ?? string.Empty, now);
        if (!checkedCertificate.Ok)
        {
            throw new SourceExporterCertificateRefusedException(checkedCertificate.Refusal!);
        }

        using var leaf = checkedCertificate.Leaf!;
        var thumbprint = Convert.ToHexString(SHA256.HashData(leaf.RawData));
        if (await _dbContext.SourceExporters.AsNoTracking()
                .FirstOrDefaultAsync(e => e.CertificateThumbprint == thumbprint, cancellationToken) is { } existing)
        {
            throw new SourceExporterAlreadyRegisteredException(existing.Name, existing.RevokedAt is not null);
        }

        var exporter = new SourceExporter
        {
            Id = Guid.NewGuid(),
            TenantId = _currentTenantAccessor.TenantId!.Value,
            ServiceAccountId = serviceAccount.Id,
            Name = name,
            SourceSystem = sourceSystem,
            CertificatePem = leaf.ExportCertificatePem(),
            CertificateThumbprint = thumbprint,
            CertificateSerial = leaf.SerialNumber.ToUpperInvariant(),
            NotBefore = new DateTimeOffset(leaf.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            NotAfter = new DateTimeOffset(leaf.NotAfter.ToUniversalTime(), TimeSpan.Zero),
            CreatedAt = now,
            CreatedByUserId = caller.UserId,
            CreatedByServiceAccountId = caller.ServiceAccountId,
        };

        _dbContext.SourceExporters.Add(exporter);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // (TenantId, CertificateThumbprint) is a real unique index: a concurrent registration of the same
            // certificate collides here instead of creating a second row.
            throw new SourceExporterAlreadyRegisteredException(name, revoked: false);
        }

        await _audit.RecordAsync(
            AuditActions.SourceExporterRegistered, "SourceExporter", exporter.Id, exporter.Name,
            $"Source system {exporter.SourceSystem}; service account '{serviceAccount.Name}' ({serviceAccount.Id}); "
            + $"certificate thumbprint {exporter.CertificateThumbprint} (serial {exporter.CertificateSerial}).",
            cancellationToken: cancellationToken);

        _logger.LogInformation(
            "Source exporter {ExporterId} ({Name}, {SourceSystem}) registered for service account {ServiceAccountId}",
            exporter.Id, exporter.Name, exporter.SourceSystem, exporter.ServiceAccountId);

        _exporters.EmitETag(Response, exporter);
        return Created($"{Collection}/{exporter.Id}", Resource(exporter, serviceAccount.Name, caller));
    }

    /// <summary>
    /// Revokes a source exporter (one-way, its row stays as history). The caller's <c>If-Match</c> is
    /// mandatory: a revocation made against a stale read must not silently replace a concurrent one.
    /// </summary>
    [HttpPost("{id:guid}/revoke")]
    public async Task<IActionResult> Revoke(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RevokeSourceExporterRequest? request,
        CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        Require(caller);

        var exporter = await FindAsync(id, cancellationToken);
        if (exporter.RevokedAt is not null)
        {
            throw new SourceExporterAlreadyRevokedException(exporter.Name);
        }

        var reason = request?.Reason?.Trim();
        if (reason is { Length: > 500 })
        {
            throw new SourceExporterRevocationReasonInvalidException();
        }

        if (reason is { Length: 0 })
        {
            reason = null;
        }

        _exporters.RequireIfMatch(Request);
        var now = _time.GetUtcNow();
        await _exporters.MutateAsync(
            Request,
            exporter,
            apply: () =>
            {
                exporter.RevokedAt = now;
                exporter.RevokedByUserId = caller.UserId;
                exporter.RevokedByServiceAccountId = caller.ServiceAccountId;
                exporter.RevocationReason = reason;
                return Task.CompletedTask;
            },
            afterCommit: () => _audit.RecordAsync(
                AuditActions.SourceExporterRevoked, "SourceExporter", exporter.Id, exporter.Name,
                $"Source system {exporter.SourceSystem}; certificate thumbprint {exporter.CertificateThumbprint}; "
                + $"reason: {reason ?? "none"}.",
                cancellationToken: cancellationToken),
            cancellationToken: cancellationToken);

        _logger.LogInformation(
            "Source exporter {ExporterId} ({Name}, {SourceSystem}) revoked", exporter.Id, exporter.Name, exporter.SourceSystem);

        var serviceAccountNames = await ServiceAccountNamesAsync([exporter], cancellationToken);
        _exporters.EmitETag(Response, exporter);
        return Ok(Resource(exporter, serviceAccountNames.GetValueOrDefault(exporter.ServiceAccountId, string.Empty), caller));
    }

    private async Task<SourceExporter> FindAsync(Guid id, CancellationToken cancellationToken) =>
        await _dbContext.SourceExporters.SingleOrDefaultAsync(e => e.Id == id, cancellationToken)
            ?? throw new SourceExporterNotFoundException(id);

    private async Task<Dictionary<Guid, string>> ServiceAccountNamesAsync(
        IReadOnlyList<SourceExporter> exporters, CancellationToken cancellationToken)
    {
        var ids = exporters.Select(e => e.ServiceAccountId).Distinct().ToList();
        return ids.Count == 0
            ? []
            : await _dbContext.ServiceAccounts.AsNoTracking()
                .Where(s => ids.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);
    }

    private static void Require(Caller caller)
    {
        if (!caller.CanManageServiceAccounts)
        {
            throw new SourceExporterAdministrationRefusedException();
        }
    }

    private sealed record Caller(bool CanManageServiceAccounts, Guid? UserId, Guid? ServiceAccountId);

    // The right gating this surface is the caller's own CanManageServiceAccounts — the same one that governs
    // the service accounts an exporter acts as, whether the caller is a service account or a logged-in user.
    private async Task<Caller> CallerAsync(CancellationToken cancellationToken)
    {
        if (_currentServiceAccountAccessor.ServiceAccountId is { } serviceAccountId)
        {
            var canManage = await _dbContext.ServiceAccounts
                .Where(s => s.Id == serviceAccountId)
                .Select(s => s.CanManageServiceAccounts)
                .SingleOrDefaultAsync(cancellationToken);
            return new Caller(canManage, UserId: null, ServiceAccountId: serviceAccountId);
        }

        if (_currentUserAccessor.UserId is { } userId)
        {
            var rights = await _userSystemRights.GetEffectiveSystemRightsAsync(userId, cancellationToken);
            return new Caller(rights.CanManageServiceAccounts, userId, ServiceAccountId: null);
        }

        return new Caller(false, UserId: null, ServiceAccountId: null);
    }

    private static SourceExporterResource Resource(SourceExporter exporter, string serviceAccountName, Caller caller)
    {
        var canRevoke = exporter.RevokedAt is null && caller.CanManageServiceAccounts;
        return new SourceExporterResource
        {
            Id = exporter.Id,
            Name = exporter.Name,
            SourceSystem = exporter.SourceSystem,
            ServiceAccountId = exporter.ServiceAccountId,
            ServiceAccountName = serviceAccountName,
            CertificateThumbprint = exporter.CertificateThumbprint,
            CertificateSerial = exporter.CertificateSerial,
            CertificatePem = exporter.CertificatePem,
            NotBefore = exporter.NotBefore,
            NotAfter = exporter.NotAfter,
            CreatedAt = exporter.CreatedAt,
            CreatedByUserId = exporter.CreatedByUserId,
            CreatedByServiceAccountId = exporter.CreatedByServiceAccountId,
            RevokedAt = exporter.RevokedAt,
            RevocationReason = exporter.RevocationReason,
            RevokedByUserId = exporter.RevokedByUserId,
            RevokedByServiceAccountId = exporter.RevokedByServiceAccountId,
            CanRevoke = canRevoke,
            Links = canRevoke
                ? [new Link("self", $"{Collection}/{exporter.Id}", "GET"), new Link("revoke", $"{Collection}/{exporter.Id}/revoke", "POST")]
                : [new Link("self", $"{Collection}/{exporter.Id}", "GET")],
        };
    }
}
