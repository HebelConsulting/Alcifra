using Alcifra.Presentation;

namespace Alcifra.ApiClient.Offline;

public sealed partial class OfflineResponder
{
    // ADR 1268: annotations are offered only where they can be applied natively — PDF and image originals. A
    // converted preview lists its existing marks read-only and creates none; deletion keeps its offline rule.
    private HttpResponseMessage AnnotationsJson(Guid documentId, Guid versionId, OfflineArchive.ArchivedVersion version)
    {
        var native = NativeAnnotations.AppliesToExtension(version.FileExtension);
        var canWrite = editable && archive.Capability(documentId)?.CanAnnotate == true;
        return Json(new
        {
            // The server's own list shape (DocumentAnnotationsController), with every write capability off:
            // a copy is read-only, so no self address rides on a row and no etag is offered to send back.
            annotations = archive.Annotations(versionId).Select(a => new
            {
                id = a.Id,
                pageIndex = a.PageIndex,
                kind = a.Kind,
                positionX = a.PositionX,
                positionY = a.PositionY,
                width = a.Width,
                height = a.Height,
                points = a.Points,
                text = a.Text,
                color = a.Color,
                authorName = a.Author,
                createdAt = a.CreatedAt,
                etag = editable ? a.Id.ToString() : string.Empty,
                canEdit = canWrite && native,
                canDelete = canWrite,
                links = editable
                    ? new[] { Link("self", $"/offline/documents/{documentId}/versions/{versionId}/annotations/{a.Id}") }
                    : Array.Empty<object>(),
            }).ToArray(),
            canCreate = canWrite && native,
            canEditContent = editable && archive.Capability(documentId)?.CanEditContent == true,
            links = new[] { Link("self", $"/offline/documents/{documentId}/versions/{versionId}/annotations") },
        });
    }
}
