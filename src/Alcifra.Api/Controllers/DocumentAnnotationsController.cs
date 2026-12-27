using System.Text.RegularExpressions;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Annotations;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Hypermedia;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Sticky notes / positional annotations pinned to a page of a document version — see
/// ADR "Document annotations (sticky notes)". Distinct from the per-document comment thread
/// (DocumentChatController): a note is pinned to a (page, x, y) spot on the rendered page and is editable.
///
/// Reading requires CanReadContent; creating (POST) + editing (PUT) require CanAnnotate (ADR "CanAnnotate
/// right") — edit is additionally author-only; deleting (DELETE) is the author OR a CanEditContent holder /
/// tenant admin. Annotations are offered only where they can be applied natively (ADR 1268): PDF and image
/// originals; a converted preview refuses creation and editing (415 ANNOTATIONS_NOT_NATIVE), its existing marks
/// are read-only (canEdit false) and still deletable. The list resource carries a CanCreate hint (= CanAnnotate
/// AND native) so a client can hide "Add note". PUT/DELETE carry If-Match (the note is IConcurrencyTracked).
/// Authorization accepts a ServiceAccount or a User.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}/versions/{versionId:guid}/annotations")]
[Authorize]
public partial class DocumentAnnotationsController : ControllerBase
{
    private readonly AlcifraDbContext _dbContext;
    private readonly ICurrentServiceAccountAccessor _currentServiceAccountAccessor;
    private readonly ICurrentUserAccessor _currentUserAccessor;
    private readonly AnnotationOperation _annotationOperation;

    public DocumentAnnotationsController(
        AlcifraDbContext dbContext,
        ICurrentServiceAccountAccessor currentServiceAccountAccessor,
        ICurrentUserAccessor currentUserAccessor,
        AnnotationOperation annotationOperation,
        Documents.DocumentAccessService access)
    {
        _dbContext = dbContext;
        _currentServiceAccountAccessor = currentServiceAccountAccessor;
        _currentUserAccessor = currentUserAccessor;
        _annotationOperation = annotationOperation;
        _access = access;
    }

    private readonly Documents.DocumentAccessService _access;

    // Plain mutable classes, not records — XmlSerializer (ADR "JSON/XML content negotiation").
    public class AnnotationResource : HypermediaResource
    {
        public Guid Id { get; set; }
        public int PageIndex { get; set; }
        // The markup kind as an int (Note=0/Highlight=1/Rectangle=2/Arrow=3), consistent with the Api's
        // enum-as-int convention (ADR "Annotation markup: highlight + shapes").
        public int Kind { get; set; }
        public double PositionX { get; set; }
        public double PositionY { get; set; }
        // The shape extent (null for a Note); box size for Highlight/Rectangle, signed end-offset for an Arrow.
        public double? Width { get; set; }
        public double? Height { get; set; }
        // A Freehand stroke's normalized path ("x,y x,y …"); null for every other kind (ADR 0525).
        public string? Points { get; set; }
        public string Text { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        // How the text is rendered (ADR 0542); null when the annotation is unstyled or draws no text.
        public AnnotationTextStyleResource? TextStyle { get; set; }
        public string AuthorName { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        // The optimistic-concurrency token to send back as If-Match on PUT/DELETE — embedded so the client
        // (which drag-moves notes) doesn't need a HEAD round-trip before each edit.
        public string Etag { get; set; } = string.Empty;
        // Client hints: whether this caller may edit (author) / delete (author or a CanEditContent holder).
        public bool CanEdit { get; set; }
        public bool CanDelete { get; set; }
    }

    // The text styling of a text-bearing annotation (ADR 0542). Used in BOTH directions — it is a value object
    // with the same shape going in and coming out, so a separate request twin would only duplicate it.
    public class AnnotationTextStyleResource
    {
        public string? FontFamily { get; set; }
        // Always positive; what it measures is SizeBasis's job, not a sign convention.
        public int? FontSizePx { get; set; }
        // 0 = CellHeight (includes internal leading), 1 = CharacterHeight — the Api's enum-as-int convention.
        public int? SizeBasis { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strikethrough { get; set; }
    }

    public class AnnotationListResource : HypermediaResource
    {
        public List<AnnotationResource> Annotations { get; set; } = [];

        // Whether this caller may create a note here (CanAnnotate AND the version is natively annotatable, ADR 1268)
        // — lets the clients hide/disable "Add note".
        public bool CanCreate { get; set; }

        // Whether this caller may create a new version of the document (CanEditContent) — what the phone's "All
        // signatures completed" gate needs, since completing a signing session files the flattened marks as one
        // (ADR 1106). A capability flag on the resource, never a second rel (ADR 0719), exactly as CanCreate is.
        public bool CanEditContent { get; set; }
    }

    public class CreateAnnotationRequest
    {
        public int PageIndex { get; set; }
        public int Kind { get; set; } // 0=Note; 1/2/3=Highlight/Rectangle/Arrow; 4/5/6/7=Stamp/Strikethrough/TextBox/Freehand
        public double PositionX { get; set; }
        public double PositionY { get; set; }
        public double? Width { get; set; }
        public double? Height { get; set; }
        public string? Points { get; set; } // Freehand only: "x,y x,y …"
        public string Text { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        public AnnotationTextStyleResource? TextStyle { get; set; } // text-bearing kinds only (ADR 0542)
    }

    public class UpdateAnnotationRequest
    {
        public int PageIndex { get; set; }
        public double PositionX { get; set; }
        public double PositionY { get; set; }
        public double? Width { get; set; }
        public double? Height { get; set; }
        public string? Points { get; set; } // Freehand only: "x,y x,y …"
        public string Text { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        public AnnotationTextStyleResource? TextStyle { get; set; } // text-bearing kinds only (ADR 0542)
    }

    private record AnnotationRow(
        Guid Id, int PageIndex, AnnotationKind Kind, double PositionX, double PositionY, double? Width, double? Height,
        string? Points, string Text, string Color, AnnotationTextStyle? TextStyle,
        Guid? CreatedByUserId, Guid? CreatedByServiceAccountId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
        Guid ConcurrencyToken, string? AuthorName);

    // A version's notes aren't paginated — a page's sticky notes are a small bounded set (like the masks list
    // or assignable-reviewers). Ordered by page then creation for a stable client render.
    [HttpGet]
    public async Task<IActionResult> List(Guid documentId, Guid versionId, CancellationToken cancellationToken)
    {
        var objectKey = await VersionObjectKeyAsync(documentId, versionId, cancellationToken);
        if (objectKey is null)
        {
            return NotFound();
        }

        var rights = await GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanReadContent)
        {
            return Forbid();
        }

        // ADR 1268: only a version whose own content is a PDF or an image original carries pages a mark can sit on.
        var native = NativeAnnotations.AppliesToObjectKey(objectKey);

        // The owned TextStyle is projected COLUMN BY COLUMN, not as `a.TextStyle`: EF cannot materialize an owned
        // dependent into an arbitrary (non-entity) projection, and doing so throws at query time (ADR 0542). The
        // nullable casts make the seven columns readable as "absent", which is what an unstyled annotation stores.
        var rows = await _dbContext.DocumentAnnotations
            .Where(a => a.DocumentVersionId == versionId)
            .OrderBy(a => a.PageIndex).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new
            {
                a.Id,
                a.PageIndex,
                a.Kind,
                a.PositionX,
                a.PositionY,
                a.Width,
                a.Height,
                a.Points,
                a.Text,
                a.Color,
                FontFamily = a.TextStyle!.FontFamily,
                FontSizePx = a.TextStyle!.FontSizePx,
                SizeBasis = a.TextStyle!.SizeBasis,
                Bold = (bool?)a.TextStyle!.Bold,
                Italic = (bool?)a.TextStyle!.Italic,
                Underline = (bool?)a.TextStyle!.Underline,
                Strikethrough = (bool?)a.TextStyle!.Strikethrough,
                a.CreatedByUserId,
                a.CreatedByServiceAccountId,
                a.CreatedAt,
                a.UpdatedAt,
                a.ConcurrencyToken,
                AuthorName = a.CreatedByUserId != null
                    ? _dbContext.Users.Where(u => u.Id == a.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault()
                    : _dbContext.ServiceAccounts.Where(s => s.Id == a.CreatedByServiceAccountId).Select(s => s.Name).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        return Ok(new AnnotationListResource
        {
            Annotations = rows
                .Select(r => new AnnotationRow(
                    r.Id, r.PageIndex, r.Kind, r.PositionX, r.PositionY, r.Width, r.Height, r.Points, r.Text, r.Color,
                    // All seven null = no style at all, the state every annotation was in before ADR 0542.
                    r.FontFamily is null && r.FontSizePx is null && r.SizeBasis is null && r.Bold is null
                        ? null
                        : new AnnotationTextStyle
                        {
                            FontFamily = r.FontFamily,
                            FontSizePx = r.FontSizePx,
                            SizeBasis = r.SizeBasis,
                            Bold = r.Bold ?? false,
                            Italic = r.Italic ?? false,
                            Underline = r.Underline ?? false,
                            Strikethrough = r.Strikethrough ?? false,
                        },
                    r.CreatedByUserId, r.CreatedByServiceAccountId, r.CreatedAt, r.UpdatedAt, r.ConcurrencyToken,
                    r.AuthorName))
                .Select(r => ToResource(documentId, versionId, r, rights.CanEditContent, native))
                .ToList(),
            CanCreate = rights.CanAnnotate && native,
            CanEditContent = rights.CanEditContent,
            Links = [new Link("self", $"/api/documents/{documentId}/versions/{versionId}/annotations", "GET")],
        });
    }

    // Standing convention: every GET action gets a companion HEAD action.
    [HttpHead]
    public async Task<IActionResult> Head(Guid documentId, Guid versionId, CancellationToken cancellationToken)
    {
        if (!await VersionExistsAsync(documentId, versionId, cancellationToken))
        {
            return NotFound();
        }

        return (await GetCallerRightsAsync(documentId, cancellationToken)).CanReadContent ? NoContent() : Forbid();
    }

    [HttpPost]
    public async Task<IActionResult> Create(Guid documentId, Guid versionId, [FromBody] CreateAnnotationRequest request, CancellationToken cancellationToken)
    {
        var result = await _annotationOperation.CreateAsync(documentId, versionId,
            new AnnotationCreateInput(request.PageIndex, request.Kind, request.PositionX, request.PositionY,
                request.Width, request.Height, request.Points, request.Text, request.Color, ToStylePayload(request.TextStyle)),
            proposedId: null, origin: null, cancellationToken);
        var resource = ToResource(documentId, versionId, ToRow(result.Annotation, result.AuthorName), canEditContent: result.Rights.CanEditContent, native: true);
        SetETag(result.Annotation.ConcurrencyToken);
        return StatusCode(StatusCodes.Status201Created, resource);
    }

    // Editing a note (text / position / colour) is author-only — a CanEditContent holder can delete but not
    // rewrite someone else's note. Requires If-Match.
    [HttpPut("{annotationId:guid}")]
    public async Task<IActionResult> Update(Guid documentId, Guid versionId, Guid annotationId, [FromBody] UpdateAnnotationRequest request, CancellationToken cancellationToken)
    {
        var result = await _annotationOperation.UpdateAsync(documentId, versionId, annotationId,
            new AnnotationUpdateInput(request.PageIndex, request.PositionX, request.PositionY, request.Width,
                request.Height, request.Points, request.Text, request.Color, ToStylePayload(request.TextStyle)),
            IfMatch(), origin: null, cancellationToken, requireIfMatch: true);
        SetETag(result.Annotation.ConcurrencyToken);
        return Ok(ToResource(documentId, versionId, ToRow(result.Annotation, result.AuthorName), result.Rights.CanEditContent, native: true));
    }

    // Deleting a note is allowed for the author OR a CanEditContent holder (a tenant admin gets CanEditContent
    // via the ACL bypass). Requires If-Match.
    [HttpDelete("{annotationId:guid}")]
    public async Task<IActionResult> Delete(Guid documentId, Guid versionId, Guid annotationId, CancellationToken cancellationToken)
    {
        await _annotationOperation.DeleteAsync(documentId, versionId, annotationId, IfMatch(), origin: null, cancellationToken,
            requireIfMatch: true);
        return NoContent();
    }

    // --- helpers -------------------------------------------------------------------------------------------

    // The audit log records the affected document by name — a small extra lookup on the low-frequency
    // annotation mutations (the controller doesn't otherwise load the document).
    private Task<string?> DocNameAsync(Guid documentId, CancellationToken cancellationToken) =>
        _dbContext.Documents.Where(d => d.Id == documentId).Select(d => d.Name).FirstOrDefaultAsync(cancellationToken);

    private Guid? IfMatch() =>
        Request.Headers.TryGetValue("If-Match", out var ifMatchValues) && Guid.TryParse(ifMatchValues.ToString().Trim('"'), out var token)
            ? token
            : null;

    private AnnotationResource ToResource(Guid documentId, Guid versionId, AnnotationRow row, bool canEditContent, bool native)
    {
        var isAuthor = _currentServiceAccountAccessor.ServiceAccountId is { } sid
            ? row.CreatedByServiceAccountId == sid
            : _currentUserAccessor.UserId is { } uid && row.CreatedByUserId == uid;

        return new AnnotationResource
        {
            Id = row.Id,
            PageIndex = row.PageIndex,
            Kind = (int)row.Kind,
            PositionX = row.PositionX,
            PositionY = row.PositionY,
            Width = row.Width,
            Height = row.Height,
            Points = row.Points,
            Text = row.Text,
            Color = row.Color,
            TextStyle = ToStyleResource(row.TextStyle),
            AuthorName = row.AuthorName ?? "Unknown",
            CreatedAt = row.CreatedAt,
            UpdatedAt = row.UpdatedAt,
            Etag = row.ConcurrencyToken.ToString(),
            // ADR 1268: an existing mark on a converted preview stays listed and deletable, never editable.
            CanEdit = isAuthor && native,
            CanDelete = isAuthor || canEditContent,
            Links = [new Link("self", $"/api/documents/{documentId}/versions/{versionId}/annotations/{row.Id}", "PUT")],
        };
    }

    private static AnnotationRow ToRow(DocumentAnnotation a, string? authorName) => new(
        a.Id, a.PageIndex, a.Kind, a.PositionX, a.PositionY, a.Width, a.Height, a.Points, a.Text, a.Color, a.TextStyle,
        a.CreatedByUserId, a.CreatedByServiceAccountId, a.CreatedAt, a.UpdatedAt, a.ConcurrencyToken, authorName);

    private static AnnotationTextStyleResource? ToStyleResource(AnnotationTextStyle? style) =>
        style is null
            ? null
            : new AnnotationTextStyleResource
            {
                FontFamily = style.FontFamily,
                FontSizePx = style.FontSizePx,
                SizeBasis = (int?)style.SizeBasis,
                Bold = style.Bold,
                Italic = style.Italic,
                Underline = style.Underline,
                Strikethrough = style.Strikethrough,
            };

    private static AnnotationTextStylePayload? ToStylePayload(AnnotationTextStyleResource? style) =>
        style is null
            ? null
            : new AnnotationTextStylePayload(style.FontFamily, style.FontSizePx, style.SizeBasis,
                style.Bold, style.Italic, style.Underline, style.Strikethrough);

    private async Task<bool> VersionExistsAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken) =>
        await _dbContext.DocumentVersions.AnyAsync(v => v.Id == versionId && v.DocumentId == documentId, cancellationToken);

    private Task<string?> VersionObjectKeyAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken) =>
        _dbContext.DocumentVersions
            .Where(v => v.Id == versionId && v.DocumentId == documentId)
            .Select(v => v.ObjectKey)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> ResolveAuthorNameAsync(Guid? userId, Guid? serviceAccountId, CancellationToken cancellationToken) =>
        userId is { } uid
            ? await _dbContext.Users.Where(u => u.Id == uid).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken)
            : await _dbContext.ServiceAccounts.Where(s => s.Id == serviceAccountId).Select(s => s.Name).SingleOrDefaultAsync(cancellationToken);

    private Task<EffectiveRights> GetCallerRightsAsync(Guid documentId, CancellationToken cancellationToken) =>
        _access.GetCallerRightsAsync(documentId, cancellationToken);

    private (Guid? UserId, Guid? ServiceAccountId) GetCallerIdentity() => _access.GetCallerIdentity();

    private void SetETag(Guid concurrencyToken) => Response.Headers.ETag = $"\"{concurrencyToken}\"";
}
