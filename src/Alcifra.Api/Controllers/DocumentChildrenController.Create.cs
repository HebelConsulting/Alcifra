using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Documents;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Hypermedia;

namespace Alcifra.Api.Controllers;

/// <summary>The create door (ADR 1230 slice 4): delegates to the shared child-creation operation.</summary>
public partial class DocumentChildrenController
{
    public class CreateChildRequest
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>Which kind of folder to create (#564 slice 2, ADR 0620) — omitted means a plain folder, as before.</summary>
        public string? FolderMask { get; set; }

        /// <summary>The mask to create, as the <c>admits</c> entry gave it (#678) — the general form of <see cref="FolderMask"/>.</summary>
        public Guid? MaskId { get; set; }

        /// <summary>The new document's index data, written in the SAME save as the document (#1634).</summary>
        public List<DocumentMetadataController.SetFieldValueGroup>? Fields { get; set; }

        /// <summary>The identity to derive the new document's id from (#2501): a stable slug, e.g. <c>tube/channel/alcifra</c>.</summary>
        public string? IdSlug { get; set; }
    }

    [HttpPost("children")]
    public async Task<IActionResult> CreateChild(Guid documentId, [FromBody] CreateChildRequest request, CancellationToken cancellationToken)
    {
        var result = await _childCreation.CreateAsync(new DocumentChildCreateInput(
            documentId,
            request.Name,
            request.MaskId,
            request.FolderMask,
            Fields: request.Fields,
            IdSlug: request.IdSlug), origin: null, cancellationToken);
        // The full listing row (ADR 1280, issue #3085): the same projection the folder listing uses, so a
        // client can insert the created document without re-listing. A folder created here has its row ready;
        // a file's row is refreshed again at finalize (which returns its own finished row, ADR 1276).
        var resource = await _summaryRows.BuildSingleAsync(result.DocumentId, cancellationToken)
            ?? new DocumentSummaryResource
            {
                Id = result.DocumentId,
                Name = result.Name,
                Links =
                [
                    new Link("self", $"/api/documents/{result.DocumentId}", "GET"),
                    new Link("versions", $"/api/documents/{result.DocumentId}/versions", "GET"),
                ],
            };
        return result.Existing
            ? Ok(resource)
            : CreatedAtAction(nameof(DocumentsController.Get), "Documents", new { documentId = result.DocumentId }, resource);
    }
}
