using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Duplicate detection by content hash (ADR "Duplicate document detection"). Given a SHA-256, returns the
/// tenant's documents whose **latest confirmed version** is byte-identical (same hash) — ACL-filtered to what
/// the caller can see, so a duplicate the caller can't access is never revealed. Backs the upload-time
/// "this file already exists" modal (reference it / file anyway / cancel); the client computes the hash of the
/// file it's about to upload and asks here before creating the document.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/duplicates")]
[Authorize]
public class DuplicatesController(Documents.DuplicateDocumentFinder finder) : ControllerBase
{
    public class DuplicatesResource : HypermediaResource
    {
        public List<DuplicateResource> Duplicates { get; set; } = [];
    }

    public class DuplicateResource : HypermediaResource
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
    }

    [HttpGet]
    public async Task<IActionResult> Find([FromQuery] string? hash, [FromQuery] string? entryId, CancellationToken cancellationToken)
    {
        var matches = await finder.FindAsync(hash, entryId, cancellationToken);
        return Ok(new DuplicatesResource
        {
            Duplicates = matches.Select(m => new DuplicateResource
            {
                Id = m.Id,
                Name = m.Name,
                Path = m.Path,
                Links = [new Link("open", $"/api/documents/{m.Id}", "GET")],
            }).ToList(),
            Links = SelfLinks(hash, entryId),
        });
    }

    // Standing convention: every GET action has a companion HEAD.
    [HttpHead]
    public IActionResult Head() => NoContent();

    private static List<Link> SelfLinks(string? hash, string? entryId) =>
        [new("self", $"/api/duplicates?hash={hash}{(entryId is null ? string.Empty : $"&entryId={Uri.EscapeDataString(entryId)}")}", "GET")];
}
