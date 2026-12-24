using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Api.Http;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Serves a strict-tier version's content as a CMS envelope addressed to the reader (#1393, ADR 0828).
/// </summary>
/// <remarks>
/// <para>
/// A SIBLING controller on the versions route rather than another action on
/// <c>DocumentVersionsController</c>, which stands at 972 lines: an exception to the 1000-line rule is not
/// the author's to grant, and this is the recipe CLAUDE.md names for exactly that — five sibling controllers
/// already share the documents routes for the same reason.
/// </para>
/// <para>
/// <b>The Api serves these bytes, and that is the existing exception rather than a new one.</b> A presigned
/// URL addresses a stored object; "this document, enveloped to this reader" is not one — it is per-reader and
/// does not exist until computed. The same reasoning as the zip ENTRY stream and the strict-tier external
/// link (ADR 0827): a byte stream that is not a stored object cannot be presigned.
/// </para>
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}/versions")]
[Authorize]
public class DocumentVersionEnvelopedContentController(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IDocumentPreviewService previews,
    StrictEnvelopeDelivery envelopes,
    StrictEnvelopeCache cachedEnvelopes,
    Audience.ContentAudience audience) : ControllerBase
{
    /// <summary>The version's content, enveloped. <c>inline</c> asks for what a viewer opens rather than saves.</summary>
    /// <remarks>
    /// <para>
    /// One route for both rels, because what differs between "open it" and "save it" is the DISPOSITION and
    /// not the bytes — except for a format no viewer can render, where <c>inline</c> resolves to the same
    /// rendition the plaintext preview would have used. That is the one asymmetry, and it is the same one the
    /// non-strict path has.
    /// </para>
    /// <para>
    /// Refuses in three ways, each distinguishable: 404 when there is no such confirmed version, 403 when the
    /// caller may not read the content, and 409 when this tenant envelopes and the caller has no usable
    /// certificate. Never plaintext.
    /// </para>
    /// </remarks>
    [HttpGet("{versionId:guid}/enveloped-content")]
    public async Task<IActionResult> Get(
        Guid documentId, Guid versionId, [FromQuery] bool inline, CancellationToken cancellationToken)
    {
        var version = await dbContext.DocumentVersions
            .Where(v => v.Id == versionId && v.DocumentId == documentId && v.Status == DocumentVersionStatus.Confirmed)
            .Select(v => new { v.ObjectKey })
            .FirstOrDefaultAsync(cancellationToken);

        if (version is null || string.IsNullOrEmpty(version.ObjectKey))
        {
            return NotFound();
        }

        // Encrypted content goes only to its audience (ADR 0983), on this door as on every other.
        if (!await access.CanReadContentAsync(documentId, cancellationToken)
            || await audience.WithholdsFromCallerAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        // Asked in this order on purpose: a tenant that does NOT envelope has no business serving from here,
        // and answering 404 says so without hinting at what the route would do elsewhere.
        if (!await envelopes.AppliesAsync(cancellationToken))
        {
            return NotFound();
        }

        // The refusal is chosen by the thing that knows WHY there are none (#1411, ADR 0859): a broken
        // module, an unlicensed one and a reader with no certificate have three different fixes, and this
        // line used to give all three the reader's.
        var certificates = await envelopes.RequireReaderCertificatesAsync(cancellationToken);

        var documentName = await dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => d.Name)
            .FirstAsync(cancellationToken);

        // For an inline read of a format no viewer renders, the RENDITION is what the reader wants — resolved
        // through the same service the plaintext path uses, so a strict tenant and an ordinary one show the
        // same document rather than two different ideas of it. It is generated server-side from plaintext,
        // which ADR 0825 permits: the boundary is never AT REST, not never in process.
        var objectKey = inline
            ? await previews.GetDisplayObjectKeyAsync(version.ObjectKey, cancellationToken)
            : version.ObjectKey;

        var extension = Path.GetExtension(objectKey);
        var fileName = string.IsNullOrEmpty(extension)
            ? documentName
            : Path.GetFileNameWithoutExtension(documentName) + extension;

        // .p7m and application/pkcs7-mime: what an S/MIME-capable reader opens. The desktop client decrypts it
        // with the card and renders the bytes it gets back (#1353).
        var envelopeFileName = Path.GetFileNameWithoutExtension(fileName) + ".p7m";
        var contentType = WebDav.ContentTypes.ForExtension(Path.GetExtension(objectKey));

        // Ranged reads (#2902, option 3) need one byte-stable envelope across requests: each build carries a fresh
        // content key, IV, date and boundary, so slices of separately built envelopes could never reassemble.
        // The cache stores the envelope for repeated ranged reads; a full read keeps the direct build below.
        Response.Headers.AcceptRanges = "bytes";
        var rangeHeader = Request.Headers.Range.ToString();
        if (!string.IsNullOrEmpty(rangeHeader))
        {
            var entry = await cachedEnvelopes.GetOrCreateAsync(
                versionId, objectKey, fileName, contentType, certificates,
                ct => envelopes.EnvelopeAsync(objectKey, fileName, certificates, ct),
                cancellationToken);
            var range = ByteRange.Parse(rangeHeader, entry.Length);
            if (range.Present && !range.Ok)
            {
                Response.Headers.ContentRange = ByteRange.Unsatisfiable(entry.Length);
                return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }

            if (range.Present)
            {
                var slice = await cachedEnvelopes.ReadRangeAsync(entry, range.From, range.To, cancellationToken);
                Response.StatusCode = StatusCodes.Status206PartialContent;
                Response.Headers.ContentRange = ByteRange.ContentRange(range.From, range.To, entry.Length);
                return File(slice, "application/pkcs7-mime", envelopeFileName);
            }

            // A Range header this door does not understand (not `bytes=`): ignore it and serve the whole envelope.
            var whole = await cachedEnvelopes.ReadWholeAsync(entry, cancellationToken);
            return File(whole, "application/pkcs7-mime", envelopeFileName);
        }

        var enveloped = await envelopes.EnvelopeAsync(objectKey, fileName, certificates, cancellationToken);
        return File(enveloped, "application/pkcs7-mime", envelopeFileName);
    }

    /// <summary>
    /// Mints the signed door for this version's content (#2710, slice 5; service ADR 0022): the SAME gate as the
    /// enveloped read — readable, not withheld, this tenant envelops, a usable certificate — and then the door carries
    /// everything one client-direct fetch needs (the certificates, the wrapped DEK, a presigned ciphertext address).
    /// The client presents the door at the service's own address and nothing else crosses either origin.
    /// </summary>
    /// <remarks>
    /// 404 where there is nothing to door (no such version, this tenant does not envelope, or the installation mints
    /// no doors), 403 where the caller may not read, 409 where the caller has no usable certificate — the same
    /// refusals as the enveloped read, chosen by the same code.
    /// </remarks>
    [HttpPost("{versionId:guid}/envelope-door")]
    public async Task<IActionResult> MintDoor(
        Guid documentId, Guid versionId, [FromQuery] bool inline, CancellationToken cancellationToken)
    {
        var version = await dbContext.DocumentVersions
            .Where(v => v.Id == versionId && v.DocumentId == documentId && v.Status == DocumentVersionStatus.Confirmed)
            .Select(v => new { v.ObjectKey })
            .FirstOrDefaultAsync(cancellationToken);

        if (version is null || string.IsNullOrEmpty(version.ObjectKey))
        {
            return NotFound();
        }

        if (!await access.CanReadContentAsync(documentId, cancellationToken)
            || await audience.WithholdsFromCallerAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        if (!await envelopes.AppliesAsync(cancellationToken))
        {
            return NotFound();
        }

        var certificates = await envelopes.RequireReaderCertificatesAsync(cancellationToken);

        var documentName = await dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => d.Name)
            .FirstAsync(cancellationToken);

        var objectKey = inline
            ? await previews.GetDisplayObjectKeyAsync(version.ObjectKey, cancellationToken)
            : version.ObjectKey;

        var extension = Path.GetExtension(objectKey);
        var fileName = string.IsNullOrEmpty(extension)
            ? documentName
            : Path.GetFileNameWithoutExtension(documentName) + extension;

        if (await envelopes.TryMintDoorAsync(documentId, versionId, objectKey, fileName, certificates, cancellationToken)
            is not { } minted)
        {
            // Doors unconfigured, or this object is plaintext within a mixed state: ADR 0543's "not available here".
            return NotFound();
        }

        return Ok(new { door = minted.Door, serviceUrl = minted.ServiceUrl });
    }

    /// <summary>The same headers with no body — the every-GET-has-a-HEAD convention.</summary>
    /// <remarks>
    /// It does NOT build the envelope: a HEAD that enveloped would do all the work and throw the answer away,
    /// on a route whose work is the expensive part. It answers whether the content COULD be served, which is
    /// what a HEAD is for here.
    /// </remarks>
    [HttpHead("{versionId:guid}/enveloped-content")]
    public async Task<IActionResult> Head(Guid documentId, Guid versionId, CancellationToken cancellationToken)
    {
        var exists = await dbContext.DocumentVersions
            .AnyAsync(v => v.Id == versionId && v.DocumentId == documentId
                && v.Status == DocumentVersionStatus.Confirmed, cancellationToken);

        if (!exists)
        {
            return NotFound();
        }

        // Encrypted content goes only to its audience (ADR 0983), on this door as on every other.
        if (!await access.CanReadContentAsync(documentId, cancellationToken)
            || await audience.WithholdsFromCallerAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        if (!await envelopes.AppliesAsync(cancellationToken))
        {
            return NotFound();
        }

        return (await envelopes.ReaderCertificatePemsAsync(cancellationToken)).Count == 0
            ? throw new Errors.Exceptions.Encryption.ContentCannotBeEnvelopedException()
            : NoContent();
    }
}
