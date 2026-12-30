using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Hypermedia;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The combined upload handshake for a new document in a folder: duplicate probe, child + Pending version
/// creation and the presigned PUT in one request. The bytes still go straight to object storage and finalize
/// at the version's own address, which answers the finished listing row (ADR 1276).
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}/uploads")]
[Authorize]
public class DocumentUploadsController(DocumentUploadStartOperation uploads) : ControllerBase
{
    public class StartUploadRequest
    {
        public string Name { get; set; } = string.Empty;

        public string? FileExtension { get; set; }

        /// <summary>The file's SHA-256 (lowercase hex), when the caller already hashed it.</summary>
        public string? Sha256Hash { get; set; }

        /// <summary>For an e-mail, its Message-ID — what catches byte-different copies of one message (#704).</summary>
        public string? EntryId { get; set; }

        /// <summary>True when the user already answered the duplicate dialog with "file anyway".</summary>
        public bool AllowDuplicate { get; set; }
    }

    public class StartUploadResponse : HypermediaResource
    {
        public Guid DocumentId { get; set; }

        public Guid VersionId { get; set; }

        public string ObjectKey { get; set; } = string.Empty;

        public Uri UploadUrl { get; set; } = null!;

        public DocumentVersionsController.UploadEncryption? Encryption { get; set; }
    }

    [HttpPost]
    public async Task<IActionResult> Start(Guid documentId, [FromBody] StartUploadRequest request, CancellationToken cancellationToken)
    {
        var started = await uploads.StartAsync(
            documentId,
            request.Name,
            request.FileExtension,
            request.Sha256Hash,
            request.EntryId,
            request.AllowDuplicate,
            cancellationToken);

        return CreatedAtAction(
            nameof(DocumentVersionsController.Get),
            "DocumentVersions",
            new { documentId = started.DocumentId, versionId = started.VersionId },
            new StartUploadResponse
            {
                DocumentId = started.DocumentId,
                VersionId = started.VersionId,
                ObjectKey = started.ObjectKey,
                UploadUrl = started.UploadUrl,
                Encryption = started.Encryption,
                Links = [new Link("self", $"/api/documents/{started.DocumentId}/versions/{started.VersionId}", "GET")],
            });
    }
}
