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

    // The last place is kept in sessionStorage per signed-in user (#2947): a full-page reload at access-token
    // expiry (the OIDC library's silent renew re-authorizes by navigating) must not drop the user out of the
    // folder and document they were in. SessionStorage is per tab, like the OIDC cache beside it.
    private const string SessionPlaceKeyPrefix = "alcifra.workbench.place.";

    private void RecordPlace(Guid folderId, Guid? selectedId)
    {
        if (_historyNavigating || _historySuppressed || folderId == Guid.Empty)
        {
            return;
        }

        var place = new WorkbenchPlace(folderId, selectedId);
        if (_history.Record(place))
        {
            SaveSessionPlace(place);
            StateHasChanged();
        }
    }

    // Synchronous in-process interop (Blazor WASM): the navigation path must not yield on a JS call before it
    // selects its row or opens its folder — an awaited interop round-trip here let a fast follow-up click race
    // the selection (the E2E tests caught the list and detail pane staying on the previous state).
    private void SaveSessionPlace(WorkbenchPlace place)
    {
        if (_myUserId is not { } userId || JS is not IJSInProcessRuntime js)
        {
            return;
        }

        try
        {
            var value = $"{place.FolderId:N}:{place.SelectedId?.ToString("N") ?? string.Empty}";
            js.InvokeVoid("sessionStorage.setItem", $"{SessionPlaceKeyPrefix}{userId:N}", value);
        }
        catch (JSException)
        {
            // sessionStorage can be unavailable (private mode / blocked storage); losing the restart place is
            // not worth interrupting the navigation over.
        }
    }

    private WorkbenchPlace? LoadSessionPlace()
    {
        if (_myUserId is not { } userId || JS is not IJSInProcessRuntime js)
        {
            return null;
        }

        try
        {
            var value = js.Invoke<string?>("sessionStorage.getItem", $"{SessionPlaceKeyPrefix}{userId:N}");
            if (value is null || value.Length == 0)
            {
                return null;
            }

            var parts = value.Split(':');
            if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var folderId) || folderId == Guid.Empty)
            {
                return null;
            }

            Guid? selectedId = Guid.TryParseExact(parts[1], "N", out var parsedSelected) ? parsedSelected : null;
            return new WorkbenchPlace(folderId, selectedId);
        }
        catch (JSException)
        {
            return null;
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

    // A deep link parked by the /go/{id} lander before this page existed (#761) is consumed exactly once,
    // through the same open-and-select path the notification bell uses. Otherwise restore the place saved
    // before the reload (#2947): the OIDC silent renew reloads the whole page at access-token expiry, and the
    // user should land back in the folder and on the row they were viewing rather than at an empty workbench.
    private async Task RestoreStartupPlaceAsync()
    {
        if (AppNav.TakePendingDeepLink() is { } deepLink)
        {
            await OpenDocumentFromNotificationAsync(deepLink.DocumentId, deepLink.ParentId, opensChat: false);
        }
        else if (LoadSessionPlace() is { } place)
        {
            await NavigateToFolderAsync(place.FolderId, place.SelectedId);
        }
    }

    [JSInvokable]
    public Task OnHistoryBack() => InvokeAsync(GoBackAsync);

    [JSInvokable]
    public Task OnHistoryForward() => InvokeAsync(GoForwardAsync);
}
