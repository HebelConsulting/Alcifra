using System.Net.Http.Json;
using Alcifra.Client.Hypermedia;
using Alcifra.Client.Models;
using Alcifra.Localization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Alcifra.Client.Services;

/// <summary>
/// The save-archive dialog's outcome (#2633): the ticked nodes in tree order — the first is the archive's primary
/// anchor (the endpoint's path) — and its own document address, from the row's advertised rels (ADR 0543).
/// </summary>
/// <param name="Filter">The optional filter in the shared grammar (#2633), already normalised by the dialog's parser;
/// null saves everything inside the ticked subtrees.</param>
public sealed record SaveArchiveSelection(Guid PrimaryId, string PrimaryName, string PrimaryDocumentHref, IReadOnlyList<Guid> AdditionalIds, string? Filter = null, bool ActiveOnly = false, bool IncludePermissions = false);

/// <summary>
/// Saves the ticked subtrees as ONE signed <c>.alcifra</c> (ADR 0961/1136, #2633): follows the primary's
/// <c>offlineArchive</c> rel and appends the further ticks as <c>anchor=</c> on that href — following a rel and adding
/// a query, never composing a path (ADR 0557). The server's own refusals (the tenant's offline policy, a missing
/// recovery certificate, the caller without an enrolled certificate, an unreadable root) surface as named codes.
/// </summary>
/// <remarks>
/// The bytes are read with the authenticated client and handed to the browser to save, exactly as the annotated-PDF
/// export is (a bare navigation would send no bearer). The rel lives on the DOCUMENT resource, so it is resolved at the
/// document's own advertised address first — resolving it from a listing row is how "Save archive…" once refused a
/// server that offers it (owner's walk, 2026-12-03, desktop).
/// </remarks>
public static class SaveArchiveDownload
{
    public static async Task SaveAsync(HttpClient http, IJSRuntime js, ISnackbar snackbar, SaveArchiveSelection selection, CancellationToken cancellationToken = default)
    {
        try
        {
            var document = await http.GetFromJsonAsync<DocumentLinksResponse>(selection.PrimaryDocumentHref, cancellationToken);
            var href = Links.Href(document?.Links, "offlineArchive")
                ?? throw new InvalidOperationException(Strings.Get("SaveArchiveUnavailable"));
            var url = selection.AdditionalIds.Count == 0
                ? href
                : $"{href}{(href.Contains('?') ? "&" : "?")}{string.Join('&', selection.AdditionalIds.Select(id => $"anchor={id:D}"))}";
            if (selection.Filter is { Length: > 0 } filter)
            {
                url += $"{(url.Contains('?') ? "&" : "?")}filter={Uri.EscapeDataString(filter)}";
            }

            using var response = await http.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            // The endpoint names the file (offline-<id>.alcifra); a proxy that drops the header falls back to the node.
            var suggested = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                ?? $"{selection.PrimaryName}.alcifra";
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var streamRef = new DotNetStreamReference(stream, leaveOpen: false);
            await js.InvokeVoidAsync("downloadFileFromStream", suggested, streamRef);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            snackbar.Add(string.Format(Strings.Get("StErrSaveArchive"), ex.Message), Severity.Error);
        }
    }
}
