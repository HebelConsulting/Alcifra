using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Errors.Exceptions.Diagnostics;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The metadata cache's per-kind counters since this process started (2026-12-28 benchmark measures): an
/// operator's read beside the periodic "Metadata cache stats" log line, so a running instance can say whether
/// a kind is answered by L1, Valkey L2 or the database without waiting for the next tick.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/diagnostics/metadata-cache")]
[Authorize]
public sealed class MetadataCacheDiagnosticsController(
    ITenantMetadataCache cache,
    ICurrentPlatformAdministratorAccessor platformAdministrator) : ControllerBase
{
    private const string Self = "/api/diagnostics/metadata-cache";

    public class KindResource
    {
        public string Kind { get; set; } = string.Empty;

        public long Requests { get; set; }

        public long L1Hits { get; set; }

        public long L2Hits { get; set; }

        public long L2Misses { get; set; }

        public long Bypasses { get; set; }

        public long DatabaseLoads { get; set; }
    }

    public class MetadataCacheStatsResource : HypermediaResource
    {
        public DateTimeOffset CapturedAt { get; set; }

        public List<KindResource> Kinds { get; set; } = [];
    }

    [HttpGet]
    public IActionResult Get()
    {
        RequirePlatformAdministrator();
        var snapshot = cache.GetSnapshot();
        return Ok(new MetadataCacheStatsResource
        {
            CapturedAt = snapshot.CapturedAt,
            Kinds = [.. snapshot.Kinds.Select(k => new KindResource
            {
                Kind = k.Kind,
                Requests = k.Requests,
                L1Hits = k.L1Hits,
                L2Hits = k.L2Hits,
                L2Misses = k.L2Misses,
                Bypasses = k.Bypasses,
                DatabaseLoads = k.DatabaseLoads,
            })],
            Links = [new Link("self", Self, "GET")],
        });
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead]
    public IActionResult Head()
    {
        RequirePlatformAdministrator();
        return NoContent();
    }

    private void RequirePlatformAdministrator()
    {
        if (platformAdministrator.PlatformAdministratorId is null)
        {
            throw new MetadataCachePlatformOnlyException();
        }
    }
}
