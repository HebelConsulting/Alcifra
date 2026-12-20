using Alcifra.Client.Models;
using Alcifra.Client.Services;
using Alcifra.Localization;
using MudBlazor;

namespace Alcifra.Client.Pages;

// Paged folder browsing (#2907): up to 200 children per page with an explicit Load more, server-side sort and
// filter parameters. Split into its own partial so the navigation file stays below the 1000-line ceiling.
public partial class Home
{
    private const int ContentsPageSize = 200;
    private string? _folderContentsNextHref;
    private bool _folderContentsLoadingMore;
    private CancellationTokenSource? _contentsQueryReload;

    // Which folder OPEN the listing belongs to (#2931). _selectedFolder is written synchronously, the rows and
    // their next-href only when the children arrive — so two opens in flight (a tree click still loading, then a
    // double-click into a folder) could resolve out of order and leave the older folder's rows under the newer
    // folder's name and tree mark. Every SelectFolderAsync claims a new generation; every load that writes the
    // listing adopts its page only while its generation is still current (and the folder on screen matches).
    private int _folderOpenEpoch;

    // The first page for a folder: sorted by its persisted order (sort=stored) until the pane asks otherwise.
    // A PURE fetch — the caller adopts the page with AdoptFirstPage after its staleness check (#2931): mutating
    // the listing state here let a superseded load overwrite the newer folder's order default and next link.
    private Task<FolderContentsPage> LoadFirstContentsPageAsync(BrowseNode folder, string? query = null) =>
        Browse.LoadContentsPageAsync(folder.Id, folder.RepositoryId,
            BrowseService.ChildrenHrefOf(folder), BrowseService.ReferencesHrefOf(folder),
            query ?? $"limit={ContentsPageSize}&sort=stored&order=asc");

    // The listing state a first page sets — the rows, the Load-more link and the folder's persisted order default
    // travel together (#2931), so no path can adopt one without the others.
    private void AdoptFirstPage(FolderContentsPage page)
    {
        _folderSortOrder = page.SortOrder ?? _folderSortOrder;
        _folderContentsNextHref = page.NextChildrenHref;
        _folderContents = page.Nodes;
    }

    // True while the folder open begun at openAt is still the one on screen (#2931): no newer open has claimed
    // the listing and _selectedFolder still names this folder.
    private bool StillCurrentFolder(BrowseNode folder, int openAt) =>
        _folderOpenEpoch == openAt && _selectedFolder?.Id == folder.Id;

    // Re-reads a folder's first page and adopts it — rows, Load-more link, order default, and the pane's
    // ephemeral header sort/filters reset — only while it is still the folder on screen (#2931). Returns the
    // rows freshly read (empty when the read was refused) so callers can look one up by name/id.
    private async Task<List<BrowseNode>> ReloadFolderContentsAsync(BrowseNode folder)
    {
        var openAt = _folderOpenEpoch;
        FolderContentsPage page;
        try
        {
            page = await LoadFirstContentsPageAsync(folder);
        }
        catch (HttpRequestException)
        {
            // Same window as SelectFolderAsync's catch: a refused open is a message, not a crash.
            if (StillCurrentFolder(folder, openAt))
            {
                Snackbar.Add(Strings.Get("FolderNoAccess"), Severity.Warning);
            }

            return [];
        }

        if (!StillCurrentFolder(folder, openAt))
        {
            return page.Nodes; // the user opened another folder while this reloaded (#2931)
        }

        AdoptFirstPage(page);
        _listPane?.ResetHeaderSort();
        return page.Nodes;
    }

    // The Load more button: the server's next-children page appended to the rows on screen.
    private async Task LoadMoreContentsAsync()
    {
        if (_folderContentsNextHref is not { } next || _folderContentsLoadingMore || _selectedFolder is not { } folder)
        {
            return;
        }

        var openAt = _folderOpenEpoch;
        _folderContentsLoadingMore = true;
        StateHasChanged();
        try
        {
            var page = await Browse.LoadMoreChildrenAsync(next, folder.RepositoryId);
            if (!StillCurrentFolder(folder, openAt))
            {
                return; // another folder was opened while this page loaded (#2931)
            }

            _folderContents = [.. _folderContents, .. page.Nodes];
            _folderContentsNextHref = page.NextChildrenHref;
        }
        catch (HttpRequestException)
        {
            Snackbar.Add(Strings.Get("FolderNoAccess"), Severity.Warning);
        }
        finally
        {
            _folderContentsLoadingMore = false;
            StateHasChanged();
        }
    }

    // A filter or column sort changed in the pane: reload the first page with the server-side query (debounced),
    // so the filter and order cover the whole folder rather than the loaded rows alone.
    private void OnContentsQueryChanged(string query)
    {
        if (_selectedFolder is not { } folder)
        {
            return;
        }

        _contentsQueryReload?.Cancel();
        var cts = new CancellationTokenSource();
        _contentsQueryReload = cts;
        _ = ReloadContentsForQueryAsync(folder, query, cts.Token);
    }

    private async Task ReloadContentsForQueryAsync(BrowseNode folder, string query, CancellationToken cancellationToken)
    {
        var openAt = _folderOpenEpoch;
        try
        {
            await Task.Delay(250, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !StillCurrentFolder(folder, openAt))
            {
                return;
            }

            var page = await Browse.LoadContentsPageAsync(folder.Id, folder.RepositoryId,
                BrowseService.ChildrenHrefOf(folder), BrowseService.ReferencesHrefOf(folder), query);
            if (cancellationToken.IsCancellationRequested || !StillCurrentFolder(folder, openAt))
            {
                return;
            }

            _folderContentsNextHref = page.NextChildrenHref;
            _folderContents = page.Nodes;
            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException)
        {
            // A newer query superseded this one.
        }
        catch (HttpRequestException)
        {
            // The pane keeps what it has; the next interaction tries again.
        }
    }

    // Returning to the Repositories tab re-reads the folder the user left. The read is asynchronous and the
    // tree stays clickable throughout: a tree click or row selection landing while it was in flight used to
    // let the OLD folder's listing overwrite the newly opened one, leaving the list showing another folder's
    // rows under the tree's mark (the 2026-12-18 benchmark's browser waits on the root row that never came).
    private async Task RefreshReturnedFolderAsync(BrowseNode folder)
    {
        var openedAt = _selectionEpoch;
        var openAt = _folderOpenEpoch;
        FolderContentsPage page;
        try
        {
            page = await LoadFirstContentsPageAsync(folder);
        }
        catch (HttpRequestException)
        {
            // Same window as SelectFolderAsync's catch: a refused open is a message, not a crash.
            if (_activeTab == Tab.Repositories && StillCurrentFolder(folder, openAt) && _selectionEpoch == openedAt)
            {
                _folderContents = [];
                Snackbar.Add(Strings.Get("FolderNoAccess"), Severity.Warning);
            }

            return;
        }

        if (_activeTab != Tab.Repositories || !StillCurrentFolder(folder, openAt) || _selectionEpoch != openedAt)
        {
            return; // the user navigated or selected while the refresh was in flight (#784's rule applied here)
        }

        AdoptFirstPage(page);
        _listPane?.ResetHeaderSort();
        if (_selectedItem is { } sel && _folderContents.FirstOrDefault(n => n.Id == sel.Id) is { } fresh)
        {
            await SelectItemAsync(fresh);
        }
    }
}
