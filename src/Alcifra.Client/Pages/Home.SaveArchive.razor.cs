using System.Net.Http.Json;
using Alcifra.Client.Dialogs;
using Alcifra.Client.Hypermedia;
using Alcifra.Client.Models;
using Alcifra.Client.Services;
using Alcifra.Localization;
using MudBlazor;

namespace Alcifra.Client.Pages;

// "Save archive…" — the web's save-archive surface (#2633, ADR 1136's web slice): the checkbox tree of the workbench's
// filing roots, seeded from the node the menu was raised on, saved into ONE signed .alcifra. The action is drawn only
// where the SERVER advertises the archive door (the templated root rel `offlineArchive`, ADR 0543) — in an opened
// archive the responder does not offer it, and the item disappears by the same rule rather than by an is-archive test.
public partial class Home
{
    private bool _canSaveArchive;

    private async Task SaveArchiveFromTreeAsync(BrowseNode node)
    {
        if (!await ArchiveAvailableAsync(node))
        {
            return;
        }

        var parameters = new DialogParameters
        {
            ["RaisedId"] = node.Id,
            ["RaisedName"] = node.Name,
            ["RaisedLinks"] = node.Links,
        };
        var dialog = await DialogService.ShowAsync<SaveArchiveDialog>(Strings.Get("CtxSaveArchive").TrimEnd('…'), parameters);
        if ((await dialog.Result) is { Canceled: false, Data: SaveArchiveSelection selection })
        {
            await SaveArchiveDownload.SaveAsync(Http, JS, Snackbar, selection);
        }
    }

    // The archive door's own refusal is asked BEFORE the picker (owner, 2026-12-30): a tenant with no recovery
    // certificate refused only after every folder was ticked. HEAD answers the same preconditions without writing
    // anything; a refusal is fetched as GET, which refuses before reading content and carries the problem sentence.
    private async Task<bool> ArchiveAvailableAsync(BrowseNode node)
    {
        try
        {
            var own = node.Links?.GetValueOrDefault("document") ?? node.Links?.GetValueOrDefault("self");
            if (own is null)
            {
                return true;
            }

            var document = await Http.GetFromJsonAsync<DocumentLinksResponse>(own);
            var offlineArchive = Links.Href(document?.Links, "offlineArchive")
                ?? throw new InvalidOperationException(Strings.Get("SaveArchiveUnavailable"));
            using var probe = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, offlineArchive));
            if (probe.IsSuccessStatusCode)
            {
                return true;
            }

            using var refusal = await Http.GetAsync(offlineArchive, HttpCompletionOption.ResponseHeadersRead);
            if (refusal.IsSuccessStatusCode)
            {
                return true;
            }

            var words = await ProblemWords.ForAsync(refusal) ?? Strings.Get("ApiErrGeneric");
            Snackbar.Add(string.Format(Strings.Get("StErrSaveArchive"), words), Severity.Error);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            Snackbar.Add(string.Format(Strings.Get("StErrSaveArchive"), ex.Message), Severity.Error);
            return false;
        }
    }
}
