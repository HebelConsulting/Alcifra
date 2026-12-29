using Microsoft.JSInterop;
using Alcifra.Client.Models;
using Alcifra.Client.Services;

namespace Alcifra.Client.Pages;

// Row adoption for the document creates (ADR 1280): a create response carries the new listing row, so the
// shell inserts it instead of re-listing the open folder. A filtered view (or a response without a row) keeps
// the reload fallback, because the server decides what a filtered listing shows.
public partial class Home
{
    private Task RunCreateAsync(Task<RowMutation> action, Guid parentId) => AdoptCreatedAsync(action, parentId);

    private async Task AdoptCreatedAsync(Task<RowMutation> action, Guid parentId)
    {
        var result = await action;
        if (!result.Ok)
        {
            return;
        }

        if (_selectedFolder is { } folder && folder.Id == parentId)
        {
            if (result.Row is { } row && _listPane?.HasFilter != true)
            {
                AdoptRowInOpenFolder(row);
            }
            else
            {
                await ReloadFolderContentsAsync(folder);
            }
        }

        // The tree holds folders, so a new folder or section must reach it; the detail pane is unchanged.
        await ReloadTreeAsync();
        StateHasChanged();
    }

    // Replaces the open folder's row for an item with a server-returned listing row (ADR 1280). Returns false
    // when the row is not in the loaded listing or a filter hides it, so the caller keeps the reload fallback.
    private bool ReplaceRowInOpenFolder(BrowseNode row)
    {
        if (_listPane?.HasFilter == true)
        {
            return false;
        }

        var index = _folderContents.FindIndex(n => n.Id == row.Id && !n.IsReference);
        if (index < 0)
        {
            return false;
        }

        _folderContents[index] = row;
        return true;
    }

    // A rename answers with the updated listing row (ADR 1280): replace the open folder's row and reselect it
    // when it is the subject; a row outside the loaded listing (or a filtered view) refreshes as before.
    private async Task RunRenameAsync(Task<RowMutation> action, Guid subjectId)
    {
        var result = await action;
        if (!result.Ok)
        {
            return;
        }

        if (result.Row is not { } row || !ReplaceRowInOpenFolder(row))
        {
            await RefreshAsync();
            return;
        }

        await ReloadTreeAsync();
        if ((_selectedNode ?? _selectedItem) is { IsReference: false } current && current.Id == subjectId)
        {
            await SelectItemAsync(row);
        }

        StateHasChanged();
    }

    // A move takes the row OUT of the open folder: drop it without re-listing; a move whose subject is not in
    // the loaded listing (a tree node) refreshes as before.
    private async Task RunMoveAsync(Task<RowMutation> action, Guid subjectId)
    {
        var result = await action;
        if (!result.Ok)
        {
            return;
        }

        var index = _folderContents.FindIndex(n => n.Id == subjectId);
        if (index < 0)
        {
            await RefreshAsync();
            return;
        }

        var removed = _folderContents[index];
        _folderContents.RemoveAt(index);
        _bulkIds.Remove(subjectId);
        await ReloadTreeAsync();
        var selected = _selectedNode ?? _selectedItem;
        if (selected is not null && selected.Id == subjectId && selected.IsReference == removed.IsReference)
        {
            await SelectItemAsync(removed);
        }

        StateHasChanged();
    }

    private void AdoptRowInOpenFolder(BrowseNode row)
    {
        var index = _folderContents.FindIndex(n => n.Id == row.Id && !n.IsReference);
        if (index >= 0)
        {
            _folderContents[index] = row;
        }
        else
        {
            _folderContents.Add(row);
        }
    }

    // Takes the node it acts on — the tree menu passes the ROW right-clicked, the ribbon the selection (ADR
    // 0559); reading _selectedFolder from the menu filed into whatever was last selected.
    //
    // Two separate questions since #854: MAY a child be created here (CanCreateChildren) and WHERE does the
    // create go (the `children` address). The rel that answered both used to be `create-child`, pointing at the
    // same URL under two names — what ADR 0719 removes.
    private async Task NewFolderAsync(BrowseNode? node)
    {
        if (node is not { CanCreateChildren: true } folder
            || BrowseService.HrefOf(folder, "children") is not { } createHref)
        {
            return;
        }

        var name = await JS.InvokeAsync<string?>("prompt", "New folder name:");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await AdoptCreatedAsync(Actions.CreatePlainFolderAsync(folder, createHref, name), folder.Id);
    }
}
