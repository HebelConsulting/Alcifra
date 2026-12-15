using Microsoft.JSInterop;
using Alcifra.Client.Models;
using Alcifra.Presentation;

namespace Alcifra.Client.Pages;

// Back/forward navigation history for the workbench (#2829): the places (folder + optional selected row) the user
// visited in this window, Back and Forward in the ribbon, and the keyboard chords. Session-only, like the history
// stack itself; a replay never records itself as a new visit.
public partial class Home
{
    private readonly NavigationHistory<WorkbenchPlace> _history = new();
    private readonly SemaphoreSlim _historyNavigationLock = new(1, 1);
    private bool _historyNavigating;
    private bool _historySuppressed;

    public bool CanGoBack => _history.CanGoBack;

    public bool CanGoForward => _history.CanGoForward;

    private readonly record struct WorkbenchPlace(Guid FolderId, Guid? SelectedId);

    private void RecordPlace(Guid folderId, Guid? selectedId)
    {
        if (_historyNavigating || _historySuppressed || folderId == Guid.Empty)
        {
            return;
        }

        if (_history.Record(new WorkbenchPlace(folderId, selectedId)))
        {
            StateHasChanged();
        }
    }

    // A user-initiated folder open (tree click, folder-row drill): records the visit after the folder is open.
    // Internal refreshes and post-mutation reloads go through SelectFolderAsync directly and record nothing.
    private async Task SelectFolderFromUserAsync(BrowseNode? folder)
    {
        // Recorded BEFORE the load awaits: the history order is the user's action order, and a later click while
        // this folder is still loading must not be followed by a stale record of the folder it started from.
        if (folder is not null && folder.Id != Guid.Empty && folder is not { PersonalKind: "intray" or "checkout" })
        {
            RecordPlace(folder.Id, null);
        }

        await SelectFolderAsync(folder);
    }

    private async Task GoBackAsync()
    {
        if (_history.TryBack(out var place))
        {
            await RestoreHistoryPlaceAsync(place);
        }
    }

    private async Task GoForwardAsync()
    {
        if (_history.TryForward(out var place))
        {
            await RestoreHistoryPlaceAsync(place);
        }
    }

    private async Task RestoreHistoryPlaceAsync(WorkbenchPlace place)
    {
        // One restore at a time: a rapid Back/Forward click waits for the one in flight instead of dropping the
        // request (the forward button is already enabled while the back restore is still loading its rows).
        await _historyNavigationLock.WaitAsync();
        _historyNavigating = true;
        try
        {
            await NavigateToFolderAsync(place.FolderId, place.SelectedId);
            if (place.SelectedId is null && _selectedFolder is { } folder
                && _selectedNode is not null && _selectedNode.Id != folder.Id)
            {
                // A same-folder restore can keep the previously selected row (SelectFolderAsync's in-flight
                // selection rule); a visit without a selection must leave the folder's own detail showing.
                _bulkIds.Clear();
                _bulkAnchorId = null;
                ClearDetail();
                await ShowFolderDetailAsync(folder);
            }
        }
        finally
        {
            _historyNavigating = false;
            _historyNavigationLock.Release();
            StateHasChanged();
        }
    }

    [JSInvokable]
    public Task OnHistoryBack() => InvokeAsync(GoBackAsync);

    [JSInvokable]
    public Task OnHistoryForward() => InvokeAsync(GoForwardAsync);
}
