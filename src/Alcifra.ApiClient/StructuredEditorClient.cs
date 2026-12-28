using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Alcifra.ApiClient;

/// <summary>
/// The read/save plumbing behind the structured contact and appointment editors (#564, ADR 0631).
/// </summary>
/// <remarks>
/// One implementation with a type parameter rather than two near-identical clients: both editors do exactly the
/// same work — follow a rel off the document, GET the resource, keep its ETag, PUT it back under
/// <c>If-Match</c> — and only the payload shape differs. That difference arrives as a lambda at the call site,
/// which is where a reader wants both the difference and the delegation.
///
/// The address is always <b>followed</b>, never composed (ADR 0543): the caller passes the row's advertised
/// <c>self</c>, and the sub-resource comes from what that document offers. A row from a children listing
/// advertises what browsing needs and not this, so resolving it costs one request (ADR 0559) — taken once, with
/// every later save going to the href already in hand rather than re-resolving it.
/// </remarks>
public sealed class StructuredEditorClient(ApiCore core, DocumentsClient documents)
{
    /// <summary>What a read returned: the parsed value, where to save it, and the token to save it with.</summary>
    /// <param name="Value">The parsed resource.</param>
    /// <param name="Href">The resource's own address — saved back to this, not to a re-derived one.</param>
    /// <param name="ETag">The document's concurrency token, required on the way back as <c>If-Match</c>.</param>
    /// <param name="CanEdit">False when the caller may read but not save, so the form opens read-only.</param>
    /// <param name="Links">
    /// The structured resource's OWN advertised addresses, kept so the raw source behind it is reached by
    /// following its <c>source</c> rel rather than by composing one (#648, ADR 0643). Carried on the read that
    /// already happened, so opening the raw box costs one request instead of two (ADR 0557).
    /// </param>
    public sealed record Loaded<T>(
        T Value, string Href, string ETag, bool CanEdit, LinkMap Links);

    /// <summary>The raw text behind a structured item, and what is needed to save it back.</summary>
    public sealed record RawSource(string Text, string Format, string ETag, bool CanEdit);

    /// <summary>
    /// Follows <paramref name="rel"/> off the document at <paramref name="documentSelfHref"/> and reads it.
    /// Returns null when the document does not advertise the rel — which is the server saying "not available
    /// to you, here, now" (ADR 0543), not an error to report.
    /// </summary>
    public async Task<Loaded<T>?> ReadAsync<T>(
        string documentSelfHref,
        string rel,
        Func<JsonElement, T> parse,
        CancellationToken cancellationToken = default)
    {
        LinkMap links;
        try
        {
            links = await documents.GetDocumentLinksAsync(documentSelfHref, cancellationToken);
        }
        catch (Exception)
        {
            return null;
        }

        if (links?.Href(rel) is not { } href)
        {
            return null;
        }

        using var request = CardRequest(href);
        using var response = await core.Http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        if (await JsonBodyAsync(response, cancellationToken) is not { } body)
        {
            return null;
        }

        // The ETag is the DOCUMENT's token, and the save needs it verbatim — quotes included, since that is
        // what If-Match compares against.
        var etag = response.Headers.ETag?.Tag ?? string.Empty;
        var canEdit = body.TryGetProperty("canEdit", out var flag) && flag.GetBoolean();

        return new Loaded<T>(
            parse(body), href, etag, canEdit,
            ApiCore.ParseLinks(body) ?? LinkMap.Empty);
    }

    /// <summary>
    /// Reads a structured item at an address the caller ALREADY HOLDS — one request, no resolution step.
    /// </summary>
    /// <remarks>
    /// <see cref="ReadAsync"/> resolves a document first and then follows a rel off it, which is right when all
    /// the caller has is the document's own address. A listing row that advertises the rel itself has already
    /// paid for that, and re-resolving would make the calendar's most-used interaction — clicking a row — cost
    /// two requests instead of one (ADR 0557). Null on any failure: a detail pane that cannot read its subject
    /// shows nothing, which is what an absent rel means anyway (ADR 0543).
    /// </remarks>
    public async Task<T?> ReadAtAsync<T>(string href, Func<JsonElement, T> parse, CancellationToken cancellationToken = default)
        where T : class
    {
        try
        {
            using var request = CardRequest(href);
            using var response = await core.Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await JsonBodyAsync(response, cancellationToken) is { } body ? parse(body) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The card read, accepting a CMS envelope beside JSON: that is the signal a strict tenant answers the card
    // enveloped to the reader's certificates (#3064) — a client that does not send it keeps reading the
    // plaintext-door refusal that stood before.
    private static HttpRequestMessage CardRequest(string href)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, href);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("application/pkcs7-mime");
        return request;
    }

    // The resource body, opening it with the reader's key where the server answered with a CMS envelope (#3064): on
    // a tenant whose doors refuse plaintext the structured cards travel the same way document content does (ADR
    // 0828). Null when an envelope cannot be opened here (a host without a key) — the caller treats that as "no
    // card", exactly as the 409 refusal it replaces used to read.
    private static async Task<JsonElement?> JsonBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var served = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        try
        {
            if (!Envelopes.IsEnvelope(served))
            {
                return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            }

            var envelope = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var (bytes, _, _) = await ApiClientSettings.EnvelopeOpener.OpenNamedAsync(envelope, served);
            return JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        catch (Exception e) when (e is EnvelopeNotOpenedException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the RAW text behind a structured item, following the <c>source</c> rel the structured resource
    /// advertised (#648). Null when it advertises none — which is the server saying there is nothing to show.
    /// </summary>
    /// <remarks>
    /// Called when the user OPENS the disclosure, not when the dialog opens. A card carrying a photo is
    /// hundreds of kilobytes, and paying for that on every Edit to populate a box most people never expand is
    /// the wrong trade — this is one deliberate request, at the moment it is asked for.
    /// </remarks>
    public async Task<RawSource?> ReadRawAsync(
        LinkMap structuredLinks, CancellationToken cancellationToken = default)
    {
        if (structuredLinks?.Href("source") is not { } href)
        {
            return null;
        }

        using var response = await core.Http.GetAsync(href, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        if (await JsonBodyAsync(response, cancellationToken) is not { } body)
        {
            return null;
        }

        return new RawSource(
            body.TryGetProperty("text", out var text) ? text.GetString() ?? string.Empty : string.Empty,
            body.TryGetProperty("format", out var format) ? format.GetString() ?? string.Empty : string.Empty,
            response.Headers.ETag?.Tag ?? string.Empty,
            body.TryGetProperty("canEdit", out var flag) && flag.GetBoolean());
    }

    /// <summary>
    /// Replaces the stored item with <paramref name="text"/> — this does NOT merge (#648).
    /// </summary>
    public async Task SaveRawAsync(
        LinkMap structuredLinks,
        string text,
        string etag,
        CancellationToken cancellationToken = default) =>
        _ = await SaveRawWithRowAsync(structuredLinks, text, etag, cancellationToken);

    /// <summary>
    /// The raw save, returning the item's LISTING row where the server sent one (ADR 1280).
    /// </summary>
    public async Task<DavEntry?> SaveRawWithRowAsync(
        LinkMap structuredLinks,
        string text,
        string etag,
        CancellationToken cancellationToken = default)
    {
        if (structuredLinks?.Href("source") is not { } href)
        {
            throw new ApiActionException("This item does not offer a raw source.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Put, href) { Content = JsonContent.Create(new { text }) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);

        using var response = await core.Http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // The two refusals a raw save has that a structured one does not — unparsable, and a changed UID —
            // both arrive as RFC 7807 with a message written for a person, so surfacing the detail is what
            // tells the user which line to fix rather than that "saving failed".
            await ApiCore.ThrowIfProblemAsync(response, "The raw item could not be saved.", cancellationToken);
        }

        return (await ReadEntriesAsync(response, cancellationToken)).FirstOrDefault();
    }

    /// <summary>
    /// Creates an item by POSTing <paramref name="payload"/> to a collection's advertised create rel, and
    /// returns the created document's own address (#631).
    /// </summary>
    /// <remarks>
    /// No <c>If-Match</c>: there is nothing yet to collide with. The href is the one the COLLECTION advertised,
    /// so the caller composes nothing — and because the create takes the editor's whole resource, this is one
    /// request rather than a create followed by a save, which would leave a half-filled contact behind if the
    /// second one failed.
    /// </remarks>
    public async Task<Guid?> CreateAsync(
        string createHref, object payload, CancellationToken cancellationToken = default) =>
        (await CreateWithRowAsync(createHref, payload, cancellationToken))?.Id;

    /// <summary>
    /// The same create, returning the created entry's LISTING row (ADR 1280) so a caller can insert it into its
    /// list instead of re-reading the collection. Null only when the server returned no parseable entry.
    /// </summary>
    public async Task<DavEntry?> CreateWithRowAsync(
        string createHref, object payload, CancellationToken cancellationToken = default)
    {
        using var response = await core.Http.PostAsync(createHref, JsonContent.Create(payload), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiCore.ThrowIfProblemAsync(response, "The entry could not be created.", cancellationToken);
            return null;
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out _)
            ? DavCollectionsClient.ParseEntry(body)
            : null;
    }

    /// <summary>
    /// Saves <paramref name="payload"/> back to the address the read came from, under its ETag.
    /// </summary>
    public async Task SaveAsync(string href, object payload, string etag, CancellationToken cancellationToken = default) =>
        _ = await SaveWithRowAsync(href, payload, etag, cancellationToken);

    /// <summary>
    /// The same save, returning the item's LISTING row where the server sent one (ADR 1280).
    /// </summary>
    public async Task<DavEntry?> SaveWithRowAsync(string href, object payload, string etag, CancellationToken cancellationToken = default) =>
        (await SaveWithRowsAsync(href, payload, etag, cancellationToken)).FirstOrDefault();

    /// <summary>
    /// The same save, returning every affected LISTING row — an appointment's scoped edit answers `rows` for
    /// the amended series and the new entry (ADR 1280).
    /// </summary>
    public async Task<IReadOnlyList<DavEntry>> SaveWithRowsAsync(string href, object payload, string etag, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, href) { Content = JsonContent.Create(payload) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);

        using var response = await core.Http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Surfaces the RFC 7807 detail when there is one — a 412 here means somebody else saved first, and
            // "the entry changed while you were editing" is the only useful thing to tell the user.
            await ApiCore.ThrowIfProblemAsync(response, "The entry could not be saved.", cancellationToken);
        }

        return await ReadEntriesAsync(response, cancellationToken);
    }

    private static async Task<IReadOnlyList<DavEntry>> ReadEntriesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            if (root.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                return rows.EnumerateArray()
                    .Where(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("id", out _))
                    .Select(DavCollectionsClient.ParseEntry)
                    .ToList();
            }

            return root.TryGetProperty("id", out _) ? [DavCollectionsClient.ParseEntry(root)] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
