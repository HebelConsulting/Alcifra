using System.Text.Json;
using Alcifra.Application.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Alcifra.Api.Documents;

/// <summary>
/// The structured cards on a tenant whose doors refuse plaintext (#3064; ADR 1072, ADR 1073).
/// </summary>
/// <remarks>
/// <para>
/// The card endpoints read their document through the client content door (<c>GetObjectForClientAsync</c>), which a
/// strict tenant's seam refuses — so a strict client saw 409 and fell back to the rendition. On such a tenant the
/// card is built from the content read IN PROCESS, as a PDF sidecar is rendered from plaintext server-side
/// (ADR 0825: the boundary is never AT REST, not never in process), and the response travels as a CMS envelope
/// addressed to the reader's certificates — the same delivery every strict read uses (ADR 0828).
/// </para>
/// <para>
/// A card arriving enveloped is READ-ONLY: <c>CanEdit</c> is false and no <c>source</c> rel is offered, because the
/// save paths still read through the client content door and stay refused on this tier.
/// </para>
/// </remarks>
public static class StructuredCardDelivery
{
    /// <summary>The content bytes for a card, and whether the response must travel as an envelope.</summary>
    /// <param name="acceptsEnvelope">
    /// Whether the caller said it can open a CMS envelope (<see cref="AcceptsEnvelope"/>). A caller that does not say
    /// so — a client from before the enveloped card — keeps the plaintext-door refusal it always got (409), so the
    /// strict tier never serves it bytes it cannot parse.
    /// </param>
    public static async Task<(byte[] Bytes, bool Enveloped)> ReadAsync(
        IObjectStorageClient storage, string objectKey, string door, bool acceptsEnvelope, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await storage.GetObjectForClientAsync(objectKey, door, cancellationToken);
            return (await ReadAllAsync(stream, cancellationToken), false);
        }
        catch (PlaintextContentRefusedException) when (acceptsEnvelope)
        {
            // The strict tier: read for the card in process and envelope the response.
            await using var stream = await storage.GetObjectAsync(objectKey, cancellationToken);
            return (await ReadAllAsync(stream, cancellationToken), true);
        }
    }

    /// <summary>Whether the caller's Accept header names a CMS envelope — the signal a card may travel enveloped.</summary>
    public static bool AcceptsEnvelope(HttpRequest request) =>
        request.Headers.Accept.Any(value => value is not null
            && value.Contains("pkcs7-mime", StringComparison.OrdinalIgnoreCase));

    /// <summary>The card resource as the API serializes it (the MVC JSON options), enveloped for the reader.</summary>
    public static async Task<IActionResult> RespondAsync(
        HttpResponse response, StrictEnvelopeDelivery envelopes, JsonSerializerOptions json,
        object resource, string fileName, bool body, CancellationToken cancellationToken)
    {
        if (!body)
        {
            await RequireCertificateAsync(response, envelopes, cancellationToken);
            return new EmptyResult();
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(resource, resource.GetType(), json);
        return new FileContentResult(
            await envelopes.EnvelopeBytesAsync(bytes, "application/json", fileName, cancellationToken),
            "application/pkcs7-mime");
    }

    /// <summary>The same, for the bytes a card endpoint decoded (a contact's photo, a mail's inline image).</summary>
    public static async Task<IActionResult> RespondBytesAsync(
        HttpResponse response, StrictEnvelopeDelivery envelopes,
        byte[] content, string contentType, string fileName, bool body, CancellationToken cancellationToken)
    {
        if (!body)
        {
            await RequireCertificateAsync(response, envelopes, cancellationToken);
            return new EmptyResult();
        }

        return new FileContentResult(
            await envelopes.EnvelopeBytesAsync(content, contentType, fileName, cancellationToken),
            "application/pkcs7-mime");
    }

    /// <summary>The file extension an envelope's inner part is named with, from its content type.</summary>
    public static string ExtensionFor(string contentType) => contentType.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        _ => ".bin",
    };

    // The HEAD the every-GET-has-a-HEAD convention asks for: whether an envelope COULD be served, without building
    // one — the same answer enveloped-content's HEAD gives.
    private static async Task RequireCertificateAsync(
        HttpResponse response, StrictEnvelopeDelivery envelopes, CancellationToken cancellationToken)
    {
        if ((await envelopes.ReaderCertificatePemsAsync(cancellationToken)).Count == 0)
        {
            throw new Errors.Exceptions.Encryption.ContentCannotBeEnvelopedException();
        }

        response.ContentType = "application/pkcs7-mime";
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}
