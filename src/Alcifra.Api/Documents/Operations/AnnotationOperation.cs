using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Annotations;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Api.Documents.Operations;

/// <summary>The annotation fields an offline journal entry or the online create request carries.</summary>
public sealed record AnnotationCreateInput(
    int PageIndex, int Kind, double PositionX, double PositionY, double? Width, double? Height,
    string? Points, string Text, string Color, AnnotationTextStylePayload? TextStyle = null);

/// <summary>The annotation fields an update may change (the kind is fixed at creation).</summary>
public sealed record AnnotationUpdateInput(
    int PageIndex, double PositionX, double PositionY, double? Width, double? Height,
    string? Points, string Text, string Color, AnnotationTextStylePayload? TextStyle = null);

public sealed record AnnotationOperationResult(
    DocumentAnnotation Annotation, string DocumentName, EffectiveRights Rights, string? AuthorName, bool IdReassigned = false);

public sealed record AnnotationDeleteOperationResult(Guid DocumentId, string DocumentName);

/// <summary>
/// The shared annotation operations (ADR 1230 slice 3): the online annotation endpoints and the offline
/// write-back applier validate, authorize, write, audit and re-index through this one class.
/// </summary>
public sealed partial class AnnotationOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IDocumentIndexQueue indexQueue,
    IAuditRecorder audit)
{
    private const int MaxFontSizePx = 127;
    private const int MaxFontFamilyLength = 128;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColorRegex();

    public async Task<AnnotationOperationResult> CreateAsync(
        Guid documentId, Guid versionId, AnnotationCreateInput input, Guid? proposedId,
        AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var version = await dbContext.DocumentVersions
            .Where(v => v.Id == versionId && v.DocumentId == documentId)
            .Select(v => new { v.TenantId, v.ObjectKey })
            .SingleOrDefaultAsync(cancellationToken);
        if (version is null)
        {
            throw DocumentNotFoundException.NotFound();
        }

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanAnnotate)
        {
            throw new DocumentAccessDeniedException("annotate");
        }

        // Annotations apply only where they land on the document's own pages (ADR 1268): a converted preview's pages
        // are one rendition, so the write is refused here — for the online endpoint and the offline write-back
        // applier alike — not merely hidden by the clients.
        if (!NativeAnnotations.AppliesToObjectKey(version.ObjectKey))
        {
            throw new AnnotationsNotNativeException();
        }

        var kind = (AnnotationKind)input.Kind;
        var points = ValidateAnnotation(kind, input.PageIndex, input.PositionX, input.PositionY,
            input.Width, input.Height, input.Points, input.Text, input.Color);
        var (createdByUserId, createdByServiceAccountId) = access.GetCallerIdentity();
        var now = DateTimeOffset.UtcNow;

        Guid annotationId;
        var reassigned = false;
        if (proposedId is { } requested && requested != Guid.Empty
            && !await dbContext.DocumentAnnotations.IgnoreQueryFilters(["TenantFilter"]).AnyAsync(a => a.Id == requested, cancellationToken))
        {
            annotationId = requested;
        }
        else
        {
            annotationId = Guid.NewGuid();
            reassigned = proposedId is { } given && given != Guid.Empty;
        }

        var annotation = new DocumentAnnotation
        {
            Id = annotationId,
            TenantId = version.TenantId,
            DocumentId = documentId,
            DocumentVersionId = versionId,
            PageIndex = input.PageIndex,
            Kind = kind,
            PositionX = input.PositionX,
            PositionY = input.PositionY,
            Width = kind is AnnotationKind.Freehand or AnnotationKind.Signature ? null : input.Width,
            Height = kind is AnnotationKind.Freehand or AnnotationKind.Signature ? null : input.Height,
            Points = points,
            Text = input.Text.Trim(),
            Color = input.Color,
            TextStyle = ToTextStyle(kind, input.TextStyle),
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.DocumentAnnotations.Add(annotation);
        await dbContext.SaveChangesAsync(cancellationToken);

        var documentName = await DocNameAsync(documentId, cancellationToken);
        await audit.RecordAsync(AuditActions.AnnotationAdded, "Document", documentId, documentName,
            $"Annotation added on page {input.PageIndex + 1}", cancellationToken: cancellationToken, offlineOrigin: origin);
        await indexQueue.EnqueueAsync(documentId, cancellationToken);
        var authorName = await ResolveAuthorNameAsync(createdByUserId, createdByServiceAccountId, cancellationToken);
        return new AnnotationOperationResult(annotation, documentName ?? string.Empty, rights, authorName, reassigned);
    }

    public async Task<AnnotationOperationResult> UpdateAsync(
        Guid documentId, Guid versionId, Guid annotationId, AnnotationUpdateInput input, Guid? ifMatch,
        AuditOfflineOrigin? origin, CancellationToken cancellationToken, bool requireIfMatch = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        var annotation = await dbContext.DocumentAnnotations
            .SingleOrDefaultAsync(a => a.Id == annotationId && a.DocumentVersionId == versionId && a.DocumentId == documentId, cancellationToken)
            ?? throw new AnnotationNotFoundException();

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanAnnotate)
        {
            throw new DocumentAccessDeniedException("edit annotations on");
        }

        // ADR 1268: an existing mark on a converted preview is read-only — listed and deletable, never editable.
        var objectKey = await dbContext.DocumentVersions
            .Where(v => v.Id == versionId && v.DocumentId == documentId)
            .Select(v => v.ObjectKey)
            .SingleOrDefaultAsync(cancellationToken);
        if (!NativeAnnotations.AppliesToObjectKey(objectKey))
        {
            throw new AnnotationsNotNativeException();
        }

        if (!IsAuthor(annotation))
        {
            throw new NotAnnotationAuthorException();
        }

        var points = ValidateAnnotation(annotation.Kind, input.PageIndex, input.PositionX, input.PositionY,
            input.Width, input.Height, input.Points, input.Text, input.Color);
        if (requireIfMatch && ifMatch is null)
        {
            throw new IfMatchRequiredException();
        }

        annotation.PageIndex = input.PageIndex;
        annotation.PositionX = input.PositionX;
        annotation.PositionY = input.PositionY;
        annotation.Width = annotation.Kind is AnnotationKind.Freehand or AnnotationKind.Signature ? null : input.Width;
        annotation.Height = annotation.Kind is AnnotationKind.Freehand or AnnotationKind.Signature ? null : input.Height;
        annotation.Points = points;
        annotation.Text = input.Text.Trim();
        annotation.Color = input.Color;
        annotation.TextStyle = ToTextStyle(annotation.Kind, input.TextStyle);
        annotation.UpdatedAt = DateTimeOffset.UtcNow;

        if (ifMatch is { } expected)
        {
            dbContext.Entry(annotation).Property(a => a.ConcurrencyToken).OriginalValue = expected;
        }

        await SaveWithConcurrencyAsync(cancellationToken);
        var documentName = await DocNameAsync(documentId, cancellationToken);
        await audit.RecordAsync(AuditActions.AnnotationEdited, "Document", documentId, documentName,
            "Annotation edited", cancellationToken: cancellationToken, offlineOrigin: origin);
        await indexQueue.EnqueueAsync(documentId, cancellationToken);
        var authorName = await ResolveAuthorNameAsync(annotation.CreatedByUserId, annotation.CreatedByServiceAccountId, cancellationToken);
        return new AnnotationOperationResult(annotation, documentName ?? string.Empty, rights, authorName);
    }

    public async Task<AnnotationDeleteOperationResult> DeleteAsync(
        Guid documentId, Guid versionId, Guid annotationId, Guid? ifMatch, AuditOfflineOrigin? origin, CancellationToken cancellationToken,
        bool requireIfMatch = false)
    {
        var annotation = await dbContext.DocumentAnnotations
            .SingleOrDefaultAsync(a => a.Id == annotationId && a.DocumentVersionId == versionId && a.DocumentId == documentId, cancellationToken)
            ?? throw new AnnotationNotFoundException();

        var rights = await access.GetCallerRightsAsync(documentId, cancellationToken);
        if (!rights.CanReadContent)
        {
            throw new DocumentAccessDeniedException("delete annotations on");
        }

        if (!IsAuthor(annotation) && !rights.CanEditContent)
        {
            throw new CannotDeleteAnnotationException();
        }

        if (requireIfMatch && ifMatch is null)
        {
            throw new IfMatchRequiredException();
        }

        if (ifMatch is { } expected)
        {
            dbContext.Entry(annotation).Property(a => a.ConcurrencyToken).OriginalValue = expected;
        }

        dbContext.DocumentAnnotations.Remove(annotation);
        await SaveWithConcurrencyAsync(cancellationToken);
        var documentName = await DocNameAsync(documentId, cancellationToken);
        await audit.RecordAsync(AuditActions.AnnotationRemoved, "Document", documentId, documentName,
            "Annotation removed", cancellationToken: cancellationToken, offlineOrigin: origin);
        await indexQueue.EnqueueAsync(documentId, cancellationToken);
        return new AnnotationDeleteOperationResult(documentId, documentName ?? string.Empty);
    }

    /// <summary>Validates an annotation and returns the canonical Freehand/signature points to store.</summary>
    internal static string? ValidateAnnotation(
        AnnotationKind kind, int pageIndex, double x, double y, double? width, double? height, string? points, string text, string color)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new InvalidAnnotationKindException();
        }

        if (pageIndex < 0)
        {
            throw new InvalidAnnotationPageException();
        }

        if (x < 0 || x > 1 || y < 0 || y > 1)
        {
            throw new InvalidAnnotationPositionException();
        }

        if (!HexColorRegex().IsMatch(color))
        {
            throw new InvalidAnnotationColorException();
        }

        if (kind == AnnotationKind.Freehand)
        {
            return CanonicalizePoints(points);
        }

        if (kind == AnnotationKind.Signature)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new EmptyAnnotationException();
            }

            return CanonicalizePoints(points);
        }

        if (kind is AnnotationKind.Note or AnnotationKind.Stamp or AnnotationKind.TextBox && string.IsNullOrWhiteSpace(text))
        {
            throw new EmptyAnnotationException();
        }

        if (kind == AnnotationKind.Note)
        {
            if ((width is { } nw && (nw < -1 || nw > 1)) || (height is { } nh && (nh < -1 || nh > 1)))
            {
                throw new InvalidAnnotationExtentException();
            }

            return null;
        }

        if (width is not { } w || height is not { } h
            || w < -1 || w > 1 || h < -1 || h > 1
            || (Math.Abs(w) < 0.001 && Math.Abs(h) < 0.001))
        {
            throw new InvalidAnnotationExtentException();
        }

        return null;
    }

    private static string CanonicalizePoints(string? points)
    {
        var strokes = (points ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (strokes.Length == 0)
        {
            throw new InvalidAnnotationPointsException();
        }

        var canonicalStrokes = new List<string>(strokes.Length);
        foreach (var stroke in strokes)
        {
            var pairs = stroke.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (pairs.Length < 2)
            {
                throw new InvalidAnnotationPointsException();
            }

            var canonical = new List<string>(pairs.Length);
            foreach (var pair in pairs)
            {
                var xy = pair.Split(',');
                if (xy.Length != 2
                    || !double.TryParse(xy[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var px)
                    || !double.TryParse(xy[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var py)
                    || px < 0 || px > 1 || py < 0 || py > 1)
                {
                    throw new InvalidAnnotationPointsException();
                }

                canonical.Add($"{px.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)},{py.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}");
            }

            canonicalStrokes.Add(string.Join(' ', canonical));
        }

        return string.Join(';', canonicalStrokes);
    }

    private static AnnotationTextStyle? ToTextStyle(AnnotationKind kind, AnnotationTextStylePayload? style)
    {
        if (style is null)
        {
            return null;
        }

        if (kind is not (AnnotationKind.Note or AnnotationKind.Stamp or AnnotationKind.TextBox))
        {
            throw new InvalidAnnotationTextStyleException("only a Note, Stamp or TextBox can carry text styling.");
        }

        if (style.FontSizePx is { } size && (size <= 0 || size > MaxFontSizePx))
        {
            throw new InvalidAnnotationTextStyleException($"the font size must be between 1 and {MaxFontSizePx} pixels.");
        }

        if (style.SizeBasis is { } basis && !Enum.IsDefined((FontSizeBasis)basis))
        {
            throw new InvalidAnnotationTextStyleException("the size basis must be 0 (cell height) or 1 (character height).");
        }

        var fontFamily = style.FontFamily?.Trim();
        if (fontFamily is { Length: > MaxFontFamilyLength })
        {
            throw new InvalidAnnotationTextStyleException($"the font family must be at most {MaxFontFamilyLength} characters.");
        }

        var mapped = new AnnotationTextStyle
        {
            FontFamily = string.IsNullOrEmpty(fontFamily) ? null : fontFamily,
            FontSizePx = style.FontSizePx,
            SizeBasis = (FontSizeBasis?)style.SizeBasis,
            Bold = style.Bold,
            Italic = style.Italic,
            Underline = style.Underline,
            Strikethrough = style.Strikethrough,
        };

        return mapped.IsEmpty ? null : mapped;
    }

    private async Task SaveWithConcurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw EtagMismatchException.ForNote();
        }
    }

    private bool IsAuthor(DocumentAnnotation annotation)
    {
        var (userId, serviceAccountId) = access.GetCallerIdentity();
        return serviceAccountId is { } sid
            ? annotation.CreatedByServiceAccountId == sid
            : userId is { } uid && annotation.CreatedByUserId == uid;
    }

    private Task<string?> DocNameAsync(Guid documentId, CancellationToken cancellationToken) =>
        dbContext.Documents.Where(d => d.Id == documentId).Select(d => d.Name).FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> ResolveAuthorNameAsync(Guid? userId, Guid? serviceAccountId, CancellationToken cancellationToken) =>
        userId is { } uid
            ? await dbContext.Users.Where(u => u.Id == uid).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken)
            : await dbContext.ServiceAccounts.Where(s => s.Id == serviceAccountId).Select(s => s.Name).SingleOrDefaultAsync(cancellationToken);
}
