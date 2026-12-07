using Alcifra.Client.Dialogs;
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
}
