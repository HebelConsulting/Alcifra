using System.IO.Compression;
using System.Text.Json;
using System.Xml.Serialization;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Alcifra.Api.Concurrency;
using Alcifra.Api.Diagnostics;
using Alcifra.Api.Errors.Exceptions.Diagnostics;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.Pagination;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Client diagnostics (#2684, ADR 1146): the resource a client reads to learn how much of its log the server wants, the
/// upload door that takes the batches, and the administrator's policy and reading surfaces. The tenant's level, with a
/// per-user override, decides everything; Off advertises NOTHING — the rel is absent from whoami, so a client is never
/// asked and never infers.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/client-diagnostics")]
[Authorize]
public class ClientDiagnosticsController(
    AlcifraDbContext dbContext,
    ClientDiagnosticsService diagnostics,
    TenantVerbs tenantVerbs,
    UserVerbs userVerbs,
    ICurrentUserAccessor currentUser,
    ICurrentTenantAccessor currentTenant,
    IUserSystemRightsResolver userSystemRights,
    IAuditRecorder audit,
    IOptions<Alcifra.Infrastructure.Diagnostics.ClientDiagnosticsOptions> options) : ControllerBase
{
    private static readonly JsonSerializerOptions UploadJson = new(JsonSerializerDefaults.Web);

    [HttpGet]
    public async Task<IActionResult> GetInfo(CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Forbid();
        }

        var (level, forced) = await diagnostics.EffectiveAsync(userId, cancellationToken);
        // Always advertised (ADR 1148): a door a rel never leads to is unreachable through the hypermedia
        // (ApiReachabilityTests). Off is stated in the BODY, and a client sends nothing until the level is above it.
        var links = new List<Link>
        {
            new("self", Url.Action(nameof(GetInfo))!, "GET"),
            new("entries", Url.Action(nameof(UploadEntries))!, "POST"),
        };

        return Ok(new ClientDiagnosticsInfoResource
        {
            Level = (int)level,
            LevelName = level.ToString(),
            Forced = forced,
            MaySilence = !forced,
            MaxEntriesPerRequest = ClientDiagnosticsLimits.MaxEntriesPerRequest,
            MaxRequestBytes = ClientDiagnosticsLimits.MaxRequestBytes,
            MaxEntriesPerUser = ClientDiagnosticsLimits.MaxEntriesPerUser,
            RetentionDays = options.Value.RetentionDays,
            Links = links,
        });
    }

    [HttpHead]
    public IActionResult GetInfoHead() => currentUser.UserId is null ? Forbid() : Ok();

    [HttpPost("entries")]
    public async Task<IActionResult> UploadEntries(CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Forbid();
        }

        var request = await ReadUploadAsync(cancellationToken);
        if (request.Entries.Count > ClientDiagnosticsLimits.MaxEntriesPerRequest)
        {
            throw new ClientDiagnosticsBatchRejectedException(
                $"a batch may carry at most {ClientDiagnosticsLimits.MaxEntriesPerRequest} entries, and this one carries {request.Entries.Count}");
        }

        var (accepted, dropped) = await diagnostics.UploadAsync(userId, request.Entries, cancellationToken);
        return Ok(new ClientDiagnosticsUploadResultResource { Accepted = accepted, Dropped = dropped });
    }

    // ---- The administrator's surfaces ---------------------------------------------------------------------------

    [HttpGet("policy")]
    public async Task<IActionResult> GetPolicy(CancellationToken cancellationToken)
    {
        if (!await IsTenantAdminAsync(cancellationToken) || await TenantAsync(cancellationToken) is not { } tenant)
        {
            return Forbid();
        }

        tenantVerbs.EmitETag(Response, tenant);
        return Ok(PolicyResource(tenant.ClientDiagnosticsLevel));
    }

    [HttpHead("policy")]
    public async Task<IActionResult> GetPolicyHead(CancellationToken cancellationToken) =>
        await IsTenantAdminAsync(cancellationToken) ? Ok() : Forbid();

    [HttpPut("policy")]
    public async Task<IActionResult> SetPolicy([FromBody] ClientDiagnosticsPolicyRequest body, CancellationToken cancellationToken)
    {
        if (!await IsTenantAdminAsync(cancellationToken) || await TenantAsync(cancellationToken) is not { } tenant)
        {
            return Forbid();
        }

        if (!ClientDiagnosticsLevels.IsDefined(body.Level))
        {
            throw new ClientDiagnosticsLevelInvalidException(body.Level);
        }

        var before = tenant.ClientDiagnosticsLevel;
        await tenantVerbs.MutateAsync(Request, tenant, apply: () =>
        {
            tenant.ClientDiagnosticsLevel = body.Level;
            return Task.CompletedTask;
        }, cancellationToken: cancellationToken);

        if (before != body.Level)
        {
            await audit.RecordAsync(AuditActions.TenantSettingsDiagnosticsUpdated, "Tenant", tenant.Id, tenant.Name,
                $"level {(ClientDiagnosticsLevels.FromStored(before)).ToString()} → {(ClientDiagnosticsLevels.FromStored(body.Level)).ToString()}",
                cancellationToken: cancellationToken);
        }

        tenantVerbs.EmitETag(Response, tenant);
        return Ok(PolicyResource(tenant.ClientDiagnosticsLevel));
    }

    [HttpGet("users/{userId:guid}")]
    public async Task<IActionResult> GetUserPolicy(Guid userId, CancellationToken cancellationToken)
    {
        if (!await IsTenantAdminAsync(cancellationToken) || await UserAsync(userId, cancellationToken) is not { } user)
        {
            return Forbid();
        }

        userVerbs.EmitETag(Response, user);
        var (effective, _) = await diagnostics.EffectiveAsync(userId, cancellationToken);
        return Ok(UserPolicyResource(user, effective));
    }

    [HttpHead("users/{userId:guid}")]
    public async Task<IActionResult> GetUserPolicyHead(Guid userId, CancellationToken cancellationToken) =>
        await IsTenantAdminAsync(cancellationToken) ? Ok() : Forbid();

    [HttpPut("users/{userId:guid}")]
    public async Task<IActionResult> SetUserPolicy(Guid userId, [FromBody] ClientDiagnosticsUserPolicyRequest body, CancellationToken cancellationToken)
    {
        if (!await IsTenantAdminAsync(cancellationToken) || await UserAsync(userId, cancellationToken) is not { } user)
        {
            return Forbid();
        }

        if (body.LevelOverride is { } level && !ClientDiagnosticsLevels.IsDefined(level))
        {
            throw new ClientDiagnosticsLevelInvalidException(level);
        }

        var before = (Override: user.ClientDiagnosticsLevelOverride, Forced: user.ClientDiagnosticsForced);
        await userVerbs.MutateAsync(Request, user, apply: () =>
        {
            user.ClientDiagnosticsLevelOverride = body.LevelOverride;
            user.ClientDiagnosticsForced = body.Forced;
            return Task.CompletedTask;
        }, cancellationToken: cancellationToken);

        if (before != (user.ClientDiagnosticsLevelOverride, user.ClientDiagnosticsForced))
        {
            await audit.RecordAsync(AuditActions.ClientDiagnosticsUserUpdated, "User", user.Id, user.DisplayName,
                $"override {(before.Override is { } o ? ClientDiagnosticsLevels.FromStored(o).ToString() : "inherit")} → "
                + $"{(user.ClientDiagnosticsLevelOverride is { } n ? ClientDiagnosticsLevels.FromStored(n).ToString() : "inherit")}, "
                + $"forced {before.Forced} → {user.ClientDiagnosticsForced}",
                cancellationToken: cancellationToken);
        }

        userVerbs.EmitETag(Response, user);
        var (effective, _) = await diagnostics.EffectiveAsync(userId, cancellationToken);
        return Ok(UserPolicyResource(user, effective));
    }

    /// <summary>The stored entries, newest first — the administrator's reading surface (<c>alcifra logs</c>).</summary>
    [HttpGet("stored")]
    public async Task<IActionResult> ListStored(
        [FromQuery] Guid? user,
        [FromQuery] int? minLevel,
        [FromQuery] DateTimeOffset? since,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        if (!await IsTenantAdminAsync(cancellationToken))
        {
            return Forbid();
        }

        var pageSize = PageSize.Resolve(limit);
        var query = dbContext.ClientDiagnosticEntries.AsQueryable();
        if (user is { } userId)
        {
            query = query.Where(e => e.UserId == userId);
        }

        if (minLevel is { } level)
        {
            query = query.Where(e => e.Level >= level);
        }

        if (since is { } from)
        {
            query = query.Where(e => e.ReceivedAt >= from);
        }

        if (Cursor.TryDecode(cursor, out var cursorTimestamp, out var cursorId))
        {
            query = query.Where(e => e.ReceivedAt < cursorTimestamp || (e.ReceivedAt == cursorTimestamp && e.Id.CompareTo(cursorId) < 0));
        }

        var fetched = await query
            .OrderByDescending(e => e.ReceivedAt).ThenByDescending(e => e.Id)
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken);
        var (page, hasMore) = Cursor.Split(fetched, pageSize);

        // Relate each row to its install (#2684): the OS lives on the presence row, joined by (UserId, InstanceId).
        var userIds = page.Select(e => e.UserId).Distinct().ToList();
        var instanceIds = page.Select(e => e.InstanceId).Distinct().ToList();
        var instances = await dbContext.ClientInstances
            .Where(i => userIds.Contains(i.UserId) && instanceIds.Contains(i.InstanceId))
            .ToDictionaryAsync(i => (i.UserId, i.InstanceId), cancellationToken);
        var names = await dbContext.Users.Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);

        var links = new List<Link> { new("self", Url.Action(nameof(ListStored), new { cursor, limit = pageSize })!, "GET") };
        if (hasMore)
        {
            links.Add(new Link("next", Url.Action(nameof(ListStored), new { cursor = Cursor.Encode(page[^1].ReceivedAt, page[^1].Id), limit = pageSize })!, "GET"));
        }

        return Ok(new ClientDiagnosticsStoredResource
        {
            Entries = [.. page.Select(e => new ClientDiagnosticsStoredEntryResource
            {
                Id = e.Id,
                UserId = e.UserId,
                UserName = names.GetValueOrDefault(e.UserId),
                ReceivedAt = e.ReceivedAt,
                ClientTimestamp = e.ClientTimestamp,
                Level = e.Level,
                LevelName = ClientDiagnosticsLevels.FromStored(e.Level).ToString(),
                Category = e.Category,
                Message = e.Message,
                Exception = e.Exception,
                ClientKind = e.ClientKind,
                ClientVersion = e.ClientVersion,
                OperatingSystem = instances.GetValueOrDefault((e.UserId, e.InstanceId))?.OperatingSystem,
                DeviceLabel = e.DeviceLabel,
                InstanceId = e.InstanceId,
                CorrelationId = e.CorrelationId,
            })],
            Links = links,
        });
    }

    // Standing convention: every GET action gets a companion HEAD action — a separate action, not relying on ASP.NET
    // Core to strip GET's body automatically.
    [HttpHead("stored")]
    public async Task<IActionResult> ListStoredHead(CancellationToken cancellationToken) =>
        await IsTenantAdminAsync(cancellationToken) ? Ok() : Forbid();

    // ---- Wiring helpers -----------------------------------------------------------------------------------------

    private async Task<ClientDiagnosticsUpload> ReadUploadAsync(CancellationToken cancellationToken)
    {
        Stream input = Request.Body;
        if (Request.Headers.ContentEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            input = new GZipStream(input, CompressionMode.Decompress);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await input.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > ClientDiagnosticsLimits.MaxRequestBytes)
            {
                throw new ClientDiagnosticsBatchRejectedException(
                    $"a batch may be at most {ClientDiagnosticsLimits.MaxRequestBytes / 1024} KiB of JSON");
            }

            buffer.Write(chunk, 0, read);
        }

        return JsonSerializer.Deserialize<ClientDiagnosticsUpload>(buffer.ToArray(), UploadJson)
            ?? new ClientDiagnosticsUpload();
    }

    private Task<Domain.Tenants.Tenant?> TenantAsync(CancellationToken cancellationToken) =>
        currentTenant.TenantId is { } tenantId
            ? dbContext.Tenants.SingleOrDefaultAsync(t => t.Id == tenantId, cancellationToken)
            : Task.FromResult<Domain.Tenants.Tenant?>(null);

    private Task<Domain.Users.User?> UserAsync(Guid userId, CancellationToken cancellationToken) =>
        dbContext.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);

    private async Task<bool> IsTenantAdminAsync(CancellationToken cancellationToken) =>
        currentUser.UserId is { } userId
        && (await userSystemRights.GetEffectiveSystemRightsAsync(userId, cancellationToken)).IsTenantAdmin;

    private ClientDiagnosticsPolicyResource PolicyResource(int level) => new()
    {
        Level = level,
        LevelName = ClientDiagnosticsLevels.FromStored(level).ToString(),
        // What can be done WITH the policy: read what the clients sent (#2684). Advertised here rather than composed
        // by the tool, so `alcifra logs` reaches the listing by following two rels from whoami.
        Links = [new Link("stored", Url.Action(nameof(ListStored))!, "GET")],
    };

    // The per-user row's own verbs (ADR 1148): its href and the PUT that sets the override — a client holding the
    // row reaches the write by following its link, never by composing the address.
    private ClientDiagnosticsUserPolicyResource UserPolicyResource(Alcifra.Domain.Users.User user, ClientDiagnosticLevel effective) => new()
    {
        UserId = user.Id,
        DisplayName = user.DisplayName,
        LevelOverride = user.ClientDiagnosticsLevelOverride,
        Forced = user.ClientDiagnosticsForced,
        EffectiveLevel = (int)effective,
        EffectiveLevelName = effective.ToString(),
        Links =
        [
            new Link("self", Url.Action(nameof(GetUserPolicy), new { userId = user.Id })!, "GET"),
            new Link("assign", Url.Action(nameof(SetUserPolicy), new { userId = user.Id })!, "PUT"),
        ],
    };

    // ---- Request/response shapes (mutable classes: XmlSerializer-compatible, ADR 0187) --------------------------

    public class ClientDiagnosticsUploadResultResource
    {
        public int Accepted { get; set; }
        public int Dropped { get; set; }
    }

    public class ClientDiagnosticsInfoResource : HypermediaResource
    {
        /// <summary>The effective level (0 off … 4 error) and its name, for a person reading the payload.</summary>
        public int Level { get; set; }
        public string LevelName { get; set; } = string.Empty;
        /// <summary>The administrator forced this level: the client may not silence it locally.</summary>
        public bool Forced { get; set; }
        public bool MaySilence { get; set; }
        public int MaxEntriesPerRequest { get; set; }
        public int MaxRequestBytes { get; set; }
        public int MaxEntriesPerUser { get; set; }
        public int RetentionDays { get; set; }
    }

    public class ClientDiagnosticsPolicyRequest
    {
        public int Level { get; set; }
    }

    public class ClientDiagnosticsPolicyResource : HypermediaResource
    {
        public int Level { get; set; }
        public string LevelName { get; set; } = string.Empty;
    }

    public class ClientDiagnosticsUserPolicyRequest
    {
        /// <summary>Null = inherit the tenant's level.</summary>
        [XmlElement(IsNullable = true)]
        public int? LevelOverride { get; set; }
        public bool Forced { get; set; }
    }

    public class ClientDiagnosticsUserPolicyResource : HypermediaResource
    {
        public Guid UserId { get; set; }
        public string? DisplayName { get; set; }
        [XmlElement(IsNullable = true)]
        public int? LevelOverride { get; set; }
        public bool Forced { get; set; }
        public int EffectiveLevel { get; set; }
        public string EffectiveLevelName { get; set; } = string.Empty;
    }

    public class ClientDiagnosticsStoredEntryResource
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string? UserName { get; set; }
        public DateTimeOffset ReceivedAt { get; set; }
        public DateTimeOffset ClientTimestamp { get; set; }
        public int Level { get; set; }
        public string LevelName { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string? Exception { get; set; }
        public string ClientKind { get; set; } = string.Empty;
        public string ClientVersion { get; set; } = string.Empty;
        public string? OperatingSystem { get; set; }
        public string? DeviceLabel { get; set; }
        public Guid InstanceId { get; set; }
        public string? CorrelationId { get; set; }
    }

    public class ClientDiagnosticsStoredResource : HypermediaResource
    {
        public List<ClientDiagnosticsStoredEntryResource> Entries { get; set; } = [];
    }
}
