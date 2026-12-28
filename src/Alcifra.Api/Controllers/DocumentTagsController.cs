using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors.Exceptions.Tags;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// A document's free-form tags/labels (ADR "Document tags") — cross-cutting, searchable categorization,
/// distinct from a mask's structured index fields. Reading requires <c>CanSee</c>; replacing the tag set
/// requires <c>CanEditIndexData</c> (tags are metadata). Tags are lightweight labels, so — like comments —
/// they aren't blocked by a legal hold / check-out. Accepts either a ServiceAccount or a User caller.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}/tags")]
[Authorize]
public class DocumentTagsController : ControllerBase
{
    private readonly AlcifraDbContext _dbContext;
    private readonly Documents.DocumentAccessService _access;
    private readonly Documents.Operations.DocumentTagsOperation _tagsOperation;
    private readonly Concurrency.DocumentVerbs _documents;
    private readonly DocumentSummaryRowBuilder _summaryRows;

    public DocumentTagsController(
        AlcifraDbContext dbContext,
        Documents.DocumentAccessService access,
        Documents.Operations.DocumentTagsOperation tagsOperation,
        Concurrency.DocumentVerbs documents,
        DocumentSummaryRowBuilder summaryRows)
    {
        _summaryRows = summaryRows;
        _dbContext = dbContext;
        _access = access;
        _tagsOperation = tagsOperation;
        _documents = documents;
    }

    public class TagsResource : HypermediaResource
    {
        public List<string> Tags { get; set; } = [];

        /// <summary>The affected folder-listing row after a tag-set replacement (ADR 1280, issue #3085).</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DocumentSummaryResource? Row { get; set; }
    }

    public class SetTagsRequest
    {
        public List<string> Tags { get; set; } = [];
    }

    [HttpGet]
    public async Task<IActionResult> Get(Guid documentId, CancellationToken cancellationToken)
    {
        var document = await _dbContext.Documents.Where(d => d.Id == documentId).Select(d => new { d.TenantId }).SingleOrDefaultAsync(cancellationToken);
        if (document is null)
        {
            return NotFound();
        }

        if (!(await GetCallerRightsAsync(documentId, cancellationToken)).CanSee)
        {
            return Forbid();
        }

        return Ok(BuildResource(documentId, await LoadTagsAsync(documentId, cancellationToken)));
    }

    [HttpHead]
    public async Task<IActionResult> Head(Guid documentId, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        return (await GetCallerRightsAsync(documentId, cancellationToken)).CanSee ? NoContent() : Forbid();
    }

    // Replaces the document's whole tag set (PUT-replaces-all, like index-data). Normalizes to trimmed
    // lowercase, dedupes, drops blanks/over-length, re-indexes, and audits.
    [HttpPut]
    public async Task<IActionResult> Set(Guid documentId, [FromBody] SetTagsRequest request, CancellationToken cancellationToken)
    {
        var result = await _tagsOperation.SetAsync(documentId, request.Tags,
            _documents.IfMatch(Request), origin: null, cancellationToken);
        var resource = BuildResource(documentId, result.Tags);
        resource.Row = await _summaryRows.BuildSingleAsync(documentId, cancellationToken);
        return Ok(resource);
    }

    private async Task<List<string>> LoadTagsAsync(Guid documentId, CancellationToken cancellationToken) =>
        await _dbContext.DocumentTags.Where(t => t.DocumentId == documentId).OrderBy(t => t.Tag).Select(t => t.Tag).ToListAsync(cancellationToken);

    private TagsResource BuildResource(Guid documentId, List<string> tags) => new()
    {
        Tags = tags,
        Links = [new Link("self", $"/api/documents/{documentId}/tags", "GET")],
    };

    private Task<EffectiveRights> GetCallerRightsAsync(Guid documentId, CancellationToken cancellationToken) =>
        _access.GetCallerRightsAsync(documentId, cancellationToken);
}
